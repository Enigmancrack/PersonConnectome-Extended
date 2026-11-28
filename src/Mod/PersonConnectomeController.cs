using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using Mod.Adapters;
using Mod.Core;
using Mod.UI;

namespace Mod
{
    [DefaultExecutionOrder(-1000)]
    public sealed class PersonConnectomeController : MonoBehaviour
    {
        // Configuration is intentionally exposed in the spawned object's inspector.
        [Range(1f, 60f)] public float TickRateHz = 10f;
        // Standing still does not need a full-rate brain. The rate returns to
        // TickRateHz as soon as the brain reports fear, motion or escape.
        [Range(1f, 60f)] public float IdleTickRateHz = 4f;
        // When a neural tick costs more than this many milliseconds, the brain
        // steps down its own tick rate instead of hitching the frame. It
        // recovers toward TickRateHz as ticks get cheaper again. 0 disables.
        public float AdaptiveBrainMsBudget = 12f;
        // One neural tick is spread across this many fixed updates, so the
        // frame cost per update shrinks proportionally (1 = no spreading).
        // The neural values are identical because spike delivery is delayed
        // by one tick; only the host-frame timing changes.
        [Range(1, 8)] public int SimulationChunks = 4;
        [Range(1f, 30f)] public float VisionRadius = 8f;
        // Engineering conversion settings, not biological calibration.
        [Range(0f, 4f)] public float WalkingRequestGain = 2f;
        [Range(0f, 120f)] public float JointSpeedDegreesPerSecond = 30f;

        private LifBrain? brain;
        private PeoplePlaygroundPersonAdapter? adapter;
        private IBodySensor? sensor;
        private IBodyActuator? actuator;
        private PersonConnectomeStatusDisplay? statusDisplay;
        private readonly ManualInputState manualInput = new();
        private float accumulator;
        private float sampleElapsed;
        private float adaptiveRateMultiplier = 1f;
        private int chunksRemaining;
        private SensoryFrame chunkFrame;
        private float chunkElapsed, chunkSensorMs, chunkBrainMs, chunkSkipped;
        private bool acceptingEvents;
        private bool pendingPoseSweep;
        // Neural limb override is off by default: the stock pose, balance and
        // upright assist keep the human standing, and the brain only steers
        // the native walking request plus fear reactions.
        private bool directFlyControl;
        private PersonBehaviour? person;
        private readonly List<SuppressedContextMenuButton> suppressedContextMenuButtons = [];
        private readonly List<ContextMenuOptionComponent> contextMenuOptions = [];
        private readonly List<LimbBehaviour> directControlLimbBuffer = [];
        private readonly List<LimbBehaviour> directControlLimbs = [];
        private readonly List<NativeAssistSnapshot> directControlSnapshotValues = [];
        private readonly Dictionary<LimbBehaviour, NativeAssistSnapshot> directControlSnapshots = [];
        private readonly List<NativePoseSnapshot> directControlPoseSnapshotValues = [];
        private readonly Dictionary<RagdollPose, NativePoseSnapshot> directControlPoseSnapshots = [];
        private const float DirectControlTopologyCheckSeconds = .25f;
        // The fingerprint catches the common root-level changes cheaply.  It
        // cannot see components added below an existing child, so periodically
        // rescan the hierarchy as a bounded fallback for modified bodies.
        private const float DirectControlHierarchyDiscoverySeconds = 2f;
        private bool directControlTopologyKnown;
        private int directControlTopologyFingerprint;
        private float nextDirectControlTopologyCheck;
        private float nextDirectControlHierarchyDiscovery;
        private float pendingDirectControlMs;
        private static readonly List<PersonConnectomeController> activeControllers = [];

        public bool DirectFlyControlEnabled => directFlyControl;

        private void Awake()
        {
            pendingPoseSweep = true;
            person = gameObject.GetComponent<PersonBehaviour>();
            adapter = new PeoplePlaygroundPersonAdapter(gameObject, VisionRadius, RegisterCollision, RegisterProjectile);
            sensor = adapter;
            actuator = adapter;
            statusDisplay = new PersonConnectomeStatusDisplay(adapter.StatusAnchor, manualInput,
                () => directFlyControl,
                SetDirectFlyControl);
            brain = LifBrain.TryCreate(out var loadStatus);
            if (brain != null) brain.SimulationChunks = SimulationChunks < 1 ? 1 : SimulationChunks;
            if (!adapter.IsUsable)
            {
                Debug.Log("Person Connectome: attachment disabled because PersonBehaviour was unavailable.");
            }
            else if (brain == null)
            {
                Debug.Log("Person Connectome: " + loadStatus + ". Active control is disabled; no fallback graph is substituted.");
            }
            else
            {
                LoadLearnedState(brain);
                Debug.Log("Person Connectome: " + loadStatus + "; learning automatic" +
                    "; fear=" + brain.FearLevel.ToString("0.00", CultureInfo.InvariantCulture) + ".");
            }
        }

        // Unity PlayerPrefs rather than file IO: People Playground compiles
        // mods with RejectShadyCode enabled, and System.IO.File plus
        // UnityEngine.Application are on its forbidden identifier list.
        private const string LearnedStateKey = "PersonConnectome.LearnedState";

        private static void LoadLearnedState(LifBrain brain)
        {
            try
            {
                var text = PlayerPrefs.GetString(LearnedStateKey, string.Empty);
                if (!string.IsNullOrEmpty(text) && brain.ImportLearnedState(text))
                {
                    Debug.Log("Person Connectome: restored learned state from PlayerPrefs.");
                }
            }
            catch (Exception e)
            {
                Debug.Log("Person Connectome: failed to restore learned state: " + e.Message);
            }
        }

        private static void SaveLearnedState(LifBrain brain)
        {
            try
            {
                PlayerPrefs.SetString(LearnedStateKey, brain.ExportLearnedState());
                PlayerPrefs.Save();
            }
            catch (Exception e)
            {
                Debug.Log("Person Connectome: failed to save learned state: " + e.Message);
            }
        }

        private void Start()
        {
            // The controller runs early for walking maintenance; defer the sweep
            // until LateUpdate so later native Start methods have created buttons.
            pendingPoseSweep = true;
        }

        private void OnEnable()
        {
            if (!activeControllers.Contains(this)) activeControllers.Add(this);
            RebalanceTickPhases();
            acceptingEvents = true;
            adapter?.ResumeSensing();
            pendingPoseSweep = true;
            statusDisplay?.SetAvailable(true);
            ApplyDirectFlyControl();
            SuppressNativePoseOptions();
        }

        private void FixedUpdate()
        {
            ApplyDirectFlyControlWithTiming();
            if (sensor == null || actuator == null || brain == null || adapter == null)
            {
                chunksRemaining = 0;
                return;
            }

            var rate = ResolveTickRate();
            var interval = 1f / rate;
            // Preserve fractional time; still process at most one tick per callback.
            accumulator += Time.fixedDeltaTime;
            sampleElapsed += Time.fixedDeltaTime;
            if (chunksRemaining > 0)
            {
                // Continue a tick whose earlier slices already ran. Each slice
                // is one slice of the same neural tick, so the sensory frame,
                // timers and counters all belong to the tick that started
                // them; only the actuator runs after the final slice.
                var sliceStarted = Time.realtimeSinceStartup;
                var command = brain.StepChunk(chunkFrame, chunkElapsed, manualInput);
                chunkBrainMs += (Time.realtimeSinceStartup - sliceStarted) * 1000f;
                chunksRemaining--;
                if (command == null) return;
                ApplyMotorCommand(command.Value);
                sampleElapsed = 0f;
                statusDisplay?.RecordTick(chunkSensorMs, chunkBrainMs, pendingDirectControlMs, chunkSkipped, brain);
                pendingDirectControlMs = 0f;
                return;
            }

            if (accumulator + .000001f >= interval)
            {
                var remaining = Mathf.Max(0f, accumulator - interval);
                var skipped = (float)Math.Floor((remaining + .000001f) / interval) * interval;
                accumulator = Mathf.Max(0f, remaining - skipped);
                var sensorStarted = Time.realtimeSinceStartup;
                adapter.UpdateVisionRadius(VisionRadius);
                var sensory = sensor.Read();
                var sensorMs = (Time.realtimeSinceStartup - sensorStarted) * 1000f;
                var brainStarted = Time.realtimeSinceStartup;
                var command = brain.StepChunk(sensory, sampleElapsed, manualInput);
                var brainMs = (Time.realtimeSinceStartup - brainStarted) * 1000f;
                // Adaptive stepping: the brain lowers its own tick rate while
                // individual ticks are too expensive, and recovers once they
                // cheapen. This trades response latency for frame stability;
                // each tick keeps the exact same neural work.
                if (AdaptiveBrainMsBudget > 0f)
                {
                    if (brainMs > AdaptiveBrainMsBudget) adaptiveRateMultiplier = Mathf.Max(.4f, adaptiveRateMultiplier * .9f);
                    else if (brainMs < AdaptiveBrainMsBudget * .5f) adaptiveRateMultiplier = Mathf.Min(1f, adaptiveRateMultiplier * 1.05f);
                }

                if (command == null)
                {
                    // The first slice ran; the remaining slices continue over
                    // the following fixed updates. The tick keeps its own
                    // timers and frame, so nothing here leaks into the next
                    // logical tick.
                    chunksRemaining = (brain.SimulationChunks < 1 ? 1 : brain.SimulationChunks) - 1;
                    chunkFrame = sensory;
                    chunkElapsed = sampleElapsed;
                    chunkSensorMs = sensorMs;
                    chunkBrainMs = brainMs;
                    chunkSkipped = skipped;
                    pendingDirectControlMs = 0f;
                    return;
                }

                ApplyMotorCommand(command.Value);
                sampleElapsed = 0f;
                statusDisplay?.RecordTick(sensorMs, brainMs, pendingDirectControlMs, skipped, brain);
                pendingDirectControlMs = 0f;
            }
        }

        private void ApplyMotorCommand(FlyMotorCommand command)
        {
            var actuatorStarted = Time.realtimeSinceStartup;
            actuator.Apply(command, true,
                JointSpeedDegreesPerSecond, WalkingRequestGain, sampleElapsed);
            pendingDirectControlMs += (Time.realtimeSinceStartup - actuatorStarted) * 1000f;
        }

        private static int ActiveControllerCount()
        {
            var count = 0;
            for (var i = 0; i < activeControllers.Count; i++)
            {
                if (activeControllers[i] != null) count++;
            }

            return count;
        }

        private static void RebalanceTickPhases()
        {
            for (var i = activeControllers.Count - 1; i >= 0; i--)
            {
                if (activeControllers[i] == null) activeControllers.RemoveAt(i);
            }

            var count = activeControllers.Count;
            if (count == 0) return;

            // Redistribute phases whenever the population changes. Each
            // controller keeps its own interval; only its position within that
            // interval moves, so no population size is hardcoded here.
            for (var i = 0; i < count; i++)
            {
                var controller = activeControllers[i];
                var interval = controller.TickInterval();
                var phase = interval * i / count;
                controller.accumulator = Mathf.Min(Mathf.Max(0f, interval - .000001f), phase);
            }
        }

        private float ResolveTickRate()
        {
            var rate = NormalizeRate(TickRateHz * adaptiveRateMultiplier, 10f);
            if (brain == null || brain.WantsFastTick) return rate;
            return Mathf.Min(rate, NormalizeRate(IdleTickRateHz, 4f));
        }

        private static float NormalizeRate(float value, float fallback)
        {
            return float.IsNaN(value) || float.IsInfinity(value) ? fallback : Mathf.Clamp(value, 1f, 60f);
        }

        private float TickInterval()
        {
            var rate = ResolveTickRate();
            return 1f / rate;
        }

        private void LateUpdate()
        {
            if (pendingPoseSweep)
            {
                pendingPoseSweep = false;
                SuppressNativePoseOptions();
            }
            ApplyDirectFlyControlWithTiming();
            (actuator ?? adapter as IBodyActuator)?.RefreshWalkingRequest();
            if (statusDisplay != null && brain != null && adapter != null)
            {
                PersonConnectomeStatusDisplay.PollHotkey();
                statusDisplay.Update(Time.unscaledDeltaTime, brain, adapter);
            }
        }

        private void OnDisable()
        {
            acceptingEvents = false;
            accumulator = 0f;
            chunksRemaining = 0;
            activeControllers.Remove(this);
            RebalanceTickPhases();
            sampleElapsed = 0f;
            pendingDirectControlMs = 0f;
            statusDisplay?.SetAvailable(false);
            manualInput.Deactivate();
            brain?.Stop();
            (actuator ?? adapter as IBodyActuator)?.Suspend();
            RestoreDirectFlyControl();
            RestoreNativePoseOptions();
        }

        private void OnDestroy()
        {
            acceptingEvents = false;
            activeControllers.Remove(this);
            manualInput.Deactivate();
            RestoreDirectFlyControl();
            RestoreNativePoseOptions();
            if (brain != null) SaveLearnedState(brain);
            sensor = null;
            actuator = null;
            adapter?.Dispose();
            statusDisplay?.Dispose();
        }

        private void SuppressNativePoseOptions()
        {
            if (brain == null || adapter == null || !adapter.IsUsable || gameObject == null)
            {
                return;
            }

            gameObject.GetComponentsInChildren(true, contextMenuOptions);
            foreach (var optionComponent in contextMenuOptions)
            {
                if (optionComponent == null || optionComponent.Buttons == null)
                {
                    continue;
                }

                for (var i = optionComponent.Buttons.Count - 1; i >= 0; i--)
                {
                    var button = optionComponent.Buttons[i];
                    if (!IsNativePoseOption(button))
                    {
                        continue;
                    }

                    suppressedContextMenuButtons.Add(new SuppressedContextMenuButton(optionComponent, button));
                    optionComponent.Buttons.RemoveAt(i);
                }
            }
        }

        private void RestoreNativePoseOptions()
        {
            for (var i = suppressedContextMenuButtons.Count - 1; i >= 0; i--)
            {
                var suppressed = suppressedContextMenuButtons[i];
                if (suppressed.Component != null && suppressed.Component.Buttons != null && !suppressed.Component.Buttons.Contains(suppressed.Button))
                {
                    suppressed.Component.Buttons.Add(suppressed.Button);
                }
            }

            suppressedContextMenuButtons.Clear();
        }

        private void SetDirectFlyControl(bool enabled)
        {
            if (directFlyControl == enabled)
            {
                if (enabled) ApplyDirectFlyControl();
                return;
            }

            directFlyControl = enabled;
            if (enabled) ApplyDirectFlyControl();
            else RestoreDirectFlyControl();
        }

        private void ApplyDirectFlyControl()
        {
            if (adapter != null)
            {
                adapter.NeuralLimbControl = directFlyControl;
            }

            if (!CanApplyDirectFlyControl())
            {
                RestoreDirectFlyControlState();
                return;
            }

            RefreshDirectControlLimbCacheIfNeeded();
            foreach (var limb in directControlLimbs)
            {
                if (limb == null)
                {
                    continue;
                }

                if (!directControlSnapshots.ContainsKey(limb))
                {
                    directControlSnapshots.Add(limb, new NativeAssistSnapshot(limb));
                }

                // Keep the connectome responsible for the motor command while
                // retaining native joints, gravity, collisions and pose state.
                limb.FakeUprightForce = 0f;
                limb.BalanceMuscleMovement = 0f;
                limb.DoBalanceJerk = false;
                limb.DoStumble = false;
            }

            // A dismembered limb can leave the hierarchy without being destroyed.
            // Restore and forget it so the snapshot cache does not grow for the
            // person's entire lifetime.
            directControlSnapshotValues.Clear();
            foreach (var snapshot in directControlSnapshots.Values)
            {
                directControlSnapshotValues.Add(snapshot);
            }

            foreach (var snapshot in directControlSnapshotValues)
            {
                if (snapshot.IsAttached(transform))
                {
                    continue;
                }

                snapshot.Restore();
                directControlSnapshots.Remove(snapshot.Limb);
            }

            ApplyDirectPoseControl();
        }

        private void ApplyDirectFlyControlWithTiming()
        {
            var started = Time.realtimeSinceStartup;
            ApplyDirectFlyControl();
            pendingDirectControlMs += (Time.realtimeSinceStartup - started) * 1000f;
        }

        private bool CanApplyDirectFlyControl()
        {
            return directFlyControl && gameObject != null && brain != null &&
                adapter != null && adapter.IsUsable && person != null;
        }

        private void RefreshDirectControlLimbCacheIfNeeded()
        {
            if (Time.time < nextDirectControlTopologyCheck && directControlTopologyKnown)
            {
                return;
            }

            nextDirectControlTopologyCheck = Time.time + DirectControlTopologyCheckSeconds;
            var fingerprint = GetDirectControlTopologyFingerprint();
            var hierarchyDiscoveryDue = Time.time >= nextDirectControlHierarchyDiscovery;
            if (directControlTopologyKnown && fingerprint == directControlTopologyFingerprint && !hierarchyDiscoveryDue)
            {
                return;
            }

            directControlTopologyKnown = true;
            directControlTopologyFingerprint = fingerprint;
            nextDirectControlHierarchyDiscovery = Time.time + DirectControlHierarchyDiscoverySeconds;
            gameObject.GetComponentsInChildren(true, directControlLimbBuffer);
            directControlLimbs.Clear();
            foreach (var limb in directControlLimbBuffer)
            {
                if (limb != null)
                {
                    directControlLimbs.Add(limb);
                }
            }
        }

        private int GetDirectControlTopologyFingerprint()
        {
            unchecked
            {
                var fingerprint = transform.childCount;
                var limbs = person == null ? null : person.Limbs;
                fingerprint = fingerprint * 31 + (limbs == null ? 0 : limbs.Length);
                if (limbs == null)
                {
                    return fingerprint;
                }

                foreach (var limb in limbs)
                {
                    fingerprint = fingerprint * 31 + (limb == null ? 0 : limb.GetHashCode());
                }

                return fingerprint;
            }
        }

        private void RestoreDirectFlyControl()
        {
            RestoreDirectFlyControlState();
        }

        private void RestoreDirectFlyControlState()
        {
            if (directControlSnapshots.Count == 0 && directControlPoseSnapshots.Count == 0)
            {
                directControlLimbBuffer.Clear();
                directControlLimbs.Clear();
                directControlTopologyKnown = false;
                nextDirectControlTopologyCheck = 0f;
                nextDirectControlHierarchyDiscovery = 0f;
                return;
            }

            foreach (var snapshot in directControlSnapshots.Values)
            {
                snapshot.Restore();
            }

            directControlSnapshots.Clear();
            directControlSnapshotValues.Clear();
            directControlLimbBuffer.Clear();
            directControlLimbs.Clear();
            directControlTopologyKnown = false;
            nextDirectControlTopologyCheck = 0f;
            nextDirectControlHierarchyDiscovery = 0f;
            RestoreDirectPoseControl();
        }

        private void ApplyDirectPoseControl()
        {
            if (person == null)
            {
                return;
            }

            var poses = person.Poses;
            if (poses != null)
            {
                foreach (var pose in poses)
                {
                    SuppressPose(pose);
                }
            }

            SuppressPose(person.ActivePose);
        }

        private void SuppressPose(RagdollPose pose)
        {
            if (pose == null)
            {
                return;
            }

            if (!directControlPoseSnapshots.ContainsKey(pose))
            {
                directControlPoseSnapshots.Add(pose, new NativePoseSnapshot(pose));
            }

            pose.ShouldStandUpright = false;
            pose.ShouldStumble = false;
            pose.UprightForceMultiplier = 0f;
            pose.ForceMultiplier = 0f;
        }

        private void RestoreDirectPoseControl()
        {
            directControlPoseSnapshotValues.Clear();
            foreach (var snapshot in directControlPoseSnapshots.Values)
            {
                directControlPoseSnapshotValues.Add(snapshot);
            }

            foreach (var snapshot in directControlPoseSnapshotValues)
            {
                snapshot.Restore();
            }

            directControlPoseSnapshots.Clear();
            directControlPoseSnapshotValues.Clear();
        }

        private sealed class NativeAssistSnapshot
        {
            private readonly LimbBehaviour limb;
            private readonly float fakeUprightForce;
            private readonly float balanceMuscleMovement;
            private readonly bool doBalanceJerk;
            private readonly bool doStumble;

            public NativeAssistSnapshot(LimbBehaviour limb)
            {
                this.limb = limb;
                fakeUprightForce = limb.FakeUprightForce;
                balanceMuscleMovement = limb.BalanceMuscleMovement;
                doBalanceJerk = limb.DoBalanceJerk;
                doStumble = limb.DoStumble;
            }

            public LimbBehaviour Limb => limb;

            public bool IsAttached(Transform root) => limb != null && limb.transform.IsChildOf(root);

            public void Restore()
            {
                if (limb == null)
                {
                    return;
                }

                limb.FakeUprightForce = fakeUprightForce;
                limb.BalanceMuscleMovement = balanceMuscleMovement;
                limb.DoBalanceJerk = doBalanceJerk;
                limb.DoStumble = doStumble;
            }
        }

        private sealed class NativePoseSnapshot
        {
            private readonly RagdollPose pose;
            private readonly bool shouldStandUpright;
            private readonly bool shouldStumble;
            private readonly float uprightForceMultiplier;
            private readonly float forceMultiplier;

            public NativePoseSnapshot(RagdollPose pose)
            {
                this.pose = pose;
                shouldStandUpright = pose.ShouldStandUpright;
                shouldStumble = pose.ShouldStumble;
                uprightForceMultiplier = pose.UprightForceMultiplier;
                forceMultiplier = pose.ForceMultiplier;
            }

            public void Restore()
            {
                if (pose == null)
                {
                    return;
                }

                pose.ShouldStandUpright = shouldStandUpright;
                pose.ShouldStumble = shouldStumble;
                pose.UprightForceMultiplier = uprightForceMultiplier;
                pose.ForceMultiplier = forceMultiplier;
            }
        }

        private static bool IsNativePoseOption(ContextMenuButton button)
        {
            return IsPoseIdentity(button.Identity) ||
                ContainsPoseDescription(button.Description);
        }

        private static bool IsPoseIdentity(string identity)
        {
            return string.Equals(identity, "startWalking", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(identity, "startProtect", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(identity, "startSit", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(identity, "startPetrified", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(identity, "startStumbling", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsPoseDescription(string description)
        {
            return !string.IsNullOrEmpty(description) &&
                description.IndexOf("animation override", StringComparison.OrdinalIgnoreCase) >= 0 &&
                (description.IndexOf("walk", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 description.IndexOf("stumbling", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 description.IndexOf("protection", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 description.IndexOf("sitting", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 description.IndexOf("resting", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private sealed class SuppressedContextMenuButton
        {
            public readonly ContextMenuOptionComponent Component;
            public readonly ContextMenuButton Button;

            public SuppressedContextMenuButton(ContextMenuOptionComponent component, ContextMenuButton button)
            {
                Component = component;
                Button = button;
            }
        }

        private void RegisterCollision(float magnitude)
        {
            if (acceptingEvents) adapter?.RegisterCollision(magnitude);
        }

        private void RegisterProjectile(float magnitude)
        {
            if (acceptingEvents) adapter?.RegisterProjectile(magnitude);
        }
    }

}
