using System;
using System.Collections.Generic;
using System.Globalization;
using Mod.UI;

namespace Mod.Core
{
    /// <summary>Validated graph contract shared by every body adapter.</summary>
    internal interface IConnectomeAsset
    {
        int NeuronCount { get; }
        int EdgeCount { get; }
        IReadOnlyList<int> Population(string name);
        int OutgoingStart(int neuronId);
        int OutgoingEnd(int neuronId);
        int TargetAt(int edgeIndex);
        float WeightAt(int edgeIndex);
        void SetWeight(int edgeIndex, float value);
        bool IsPlasticSource(int neuronId);
        sbyte SignAt(int neuronId);
        string SuperclassAt(int neuronId);
        string SideAt(int neuronId);
        void SetPopulation(string name, int[] ids);
    }

    // One authoritative LIF implementation. It is compiled into the game script
    // and the game-independent runtime tests; Unity-specific asset loading stays
    // behind IConnectomeAsset in ConnectomeAsset.cs.
    internal sealed partial class LifBrain
    {
        public BrainMapSample? BrainMap => (asset as ModAsset)?.BrainMap;

        private readonly IConnectomeAsset asset;
        private readonly float[] potential;
        private readonly long[] refractoryUntil;
        private float[] pending;
        private IdSet pendingIds;
        private IdSet active;
        private readonly IdSet priority;
        private readonly IdSet scheduled;
        private readonly IdSet fired;
        private float[] nextPending;
        private IdSet nextPendingIds;
        private IdSet nextActive;
        private readonly int[] orderedActive;
        private int orderedActiveCount;
        private FlyMotorCommand lastCommand;
        private bool stopped;
        private long simulationTick;
        private long backlogCursor;
        private int chunkCursor = -1;
        private int processedThisStep;
        private int droppedThisStep;
        private int decayedThisStep;
        private float lightDrive, audioDrive, touchDrive, damageDrive, regionalTouchDrive, smallVisualDrive, opticRollDrive, gravityDrive, jointDrive, hotDrive, coldDrive, approachDrive, effectiveVisualThreatDrive;
        private float weaponCueDrive, explosiveCueDrive, muzzleCueDrive, muzzleAudioDrive, blastPressureDrive, hearingDampDrive, visionDampDrive;
        private float liquidTasteDrive, numbnessDrive, submergeDrive, painDrive;
        // Vertical water geometry. Depth is how far the head is below the
        // surface; surface is the opposite state (body in water, head clear,
        // no floor). Both feed appended afferents, not a behaviour branch.
        private float waterDepthDrive, waterSurfaceDrive;
        // Appended human motor-control afferents. Values are normalized encoder
        // amplitudes; the tier helpers turn each into a thermometer code over
        // the new spiking populations.
        private float vestibularDrive, vestibularTurnDrive, proprioceptiveDrive, nociceptiveDrive, cerebellarErrorDrive;
        private int nociceptiveRegion, nociceptiveSide;
        // Decoded human motor requests. Filters are per brain so two persons
        // never share a withdrawal or support trace.
        private float posturalToneFilter, rightingFilter, supportLeftFilter, supportRightFilter, cerebellarFilter;
        private float withdrawalHeadFilter, withdrawalCoreFilter;
        private float withdrawalArmLeftFilter, withdrawalArmRightFilter, withdrawalLegLeftFilter, withdrawalLegRightFilter;
        // Sensorimotor core decoded channels. Filters are per brain so two
        // bodies never share a cortical or basal-ganglia readout.
        private float thalamicRelayFilter, corticalDriveFilter;
        private float corticalArmLeftFilter, corticalArmRightFilter, corticalLegLeftFilter, corticalLegRightFilter, corticalCoreFilter, corticalHeadFilter;
        private float basalGangliaFilter;
        // Human cortex decoded channels.
        private float arousalFilter, insularFilter, collapseFilter, panicFilter, staggerFilter;
        private float thrashArmsFilter, thrashLegsFilter, crouchFilter, kickFilter;
        // Survival priority and the surface gasp pulse (brainstem loop).
        private float survivalFilter, gaspFilter;
        private float dodgeLeftFilter, dodgeRightFilter, backOffFilter, approachFilter;
        // Swim oscillator readouts. The spinal half-centres alternate, so the
        // left and right firing fractions are decoded separately; the signed
        // difference is only telemetry.
        private float swimFlexFilter, swimExtendFilter;
        private int shutdownState;
        private float foodNearbyDrive, foodContactDrive;
        private float flyEscapeCooldown, flyEscapeQuiet, flyEscapeEvidenceSeconds, flyEscapeActive;
        private bool flyEscapeArmed = true;
        private int sensoryQueued;
        private bool hasPreviousLight;
        private float previousLight, lightOnDrive, lightOffDrive;
        private float forwardFilter, backwardFilter, yawFilter;
        private const int MaxSpikesPerStep = 24000;
        private const int RefractoryTicks = 5;
        private const float DefaultStepSeconds = .05f;
        private const string FlyLegPopulation = "motor:leg";
        // Ongoing background activity: a stochastic point process drives one
        // small afferent population at a time. It replaces the earlier
        // scheduled 5-12 s "bout", which was a timer rather than brain
        // activity. The connectome still decides whether anything reaches the
        // motor populations. Large ambient populations (input:light has 6091
        // neurons) are excluded so an event cannot cost like a full walk.
        private const float SpontaneousAmplitude = .55f;
        private const float SpontaneousEventsPerSecond = 1.6f;
        private static readonly string[] SpontaneousPopulations =
        [
            "input:gravity", "input:joint-position", "input:joint-motion", "input:joint-load",
            "input:touch-legs", "input:touch-arms", "input:touch-head", "input:touch-core",
            "input:auditory"
        ];
        private float spontaneousAccumulator;
        private int spontaneousTicksRemaining;
        private int spontaneousPopulation = -1, spontaneousBouts;
        private float spontaneousDirection;
        // Test brains use synthetic graphs that do not contain the real
        // afferent populations; keep their tick-by-tick expectations clean.
        private bool spontaneousEnabled = true;

        private LifBrain(IConnectomeAsset asset)
        {
            this.asset = asset ?? throw new ArgumentNullException(nameof(asset));
            potential = new float[asset.NeuronCount];
            refractoryUntil = new long[asset.NeuronCount];
            pending = new float[asset.NeuronCount];
            nextPending = new float[asset.NeuronCount];
            pendingIds = new IdSet(asset.NeuronCount);
            active = new IdSet(asset.NeuronCount);
            nextPendingIds = new IdSet(asset.NeuronCount);
            nextActive = new IdSet(asset.NeuronCount);
            priority = new IdSet(asset.NeuronCount);
            scheduled = new IdSet(asset.NeuronCount);
            fired = new IdSet(asset.NeuronCount);
            orderedActive = new int[asset.NeuronCount];
            postTrace = new float[asset.NeuronCount];
            postTraceTick = new int[asset.NeuronCount];
            postTraceIds = new IdSet(asset.NeuronCount);
            InitializeLearning();
        }

        public string Status => ConnectomeAssetIdentity.ShortName + " " + asset.NeuronCount + " neurons / " + asset.EdgeCount +
            (stopped ? " STOPPED" : " queued=" + pendingIds.Count + " input-integrated=" + processedThisStep +
            " dropped-spikes=" + droppedThisStep + " fired=" + fired.Count + " input=" + Format(LastSensoryDrive) +
            " request-forward=" + Format(lastCommand.FlyForward));

        public string DisplaySummary
        {
            get
            {
                if (stopped)
                {
                    return "NEURAL: STOPPED\n  queued=0  integrated=0  decay-only=0  dropped-spikes=0  fired=0";
                }

                var scheduler = droppedThisStep > 0 ? "OVERLOADED" : "STEADY";
                return "NEURAL:\n  input=" + Format(LastSensoryDrive) + "  queued=" + pendingIds.Count + "  active=" + active.Count +
                    "\n  integrated=" + processedThisStep + "  decay-only=" + decayedThisStep + "  dropped-spikes=" + droppedThisStep +
                    "\n  fired=" + fired.Count + "/" + MaxSpikesPerStep + "  scheduler=" + scheduler +
                    (droppedThisStep > 0 ? "\nFiring-event limit reached; dropped spikes are not deferred. This is not a CPU-time measurement." : "");
            }
        }

        public string DisplayInputSummary => stopped ? "INPUT: STOPPED" :
            "LIVE ENCODER REQUESTS (normalized amplitudes, not Hz):\n  light=" + Format(lightDrive) + "  audio=" + Format(audioDrive) +
            "  broad-touch=" + Format(touchDrive) + "  injury-proxy=" + Format(damageDrive) + "  regional-touch=" + Format(regionalTouchDrive) +
            "\n  gravity-proxy=" + Format(gravityDrive) + "  joints=" + Format(jointDrive) + "  small-visual=" + Format(smallVisualDrive) + "  optic-roll=" + Format(opticRollDrive) +
            "\n  light-level change ON=" + Format(lightOnDrive) + "  OFF=" + Format(lightOffDrive) +
            "\n  warm=" + Format(hotDrive) + "  cool=" + Format(coldDrive) + "  approach-proxy=" + Format(approachDrive) + "  effective-visual-threat=" + Format(effectiveVisualThreatDrive) +
            "\n  weapon=" + Format(weaponCueDrive) + "  explosive=" + Format(explosiveCueDrive) + "  muzzle=" + Format(muzzleCueDrive) + "  muzzle-audio=" + Format(muzzleAudioDrive) + "  blast=" + Format(blastPressureDrive) + "  submerge=" + Format(submergeDrive) + "  pain=" + Format(painDrive) +
            "  hearing-damp=" + Format(hearingDampDrive) + "  vision-damp=" + Format(visionDampDrive) +
            "\n  liquid-taste=" + Format(liquidTasteDrive) + "  numbness=" + Format(numbnessDrive) +
            "\n  vestibular=" + Format(vestibularDrive) + "  vestibular-turn=" + Format(vestibularTurnDrive) +
            "  proprioceptive=" + Format(proprioceptiveDrive) + "  nociceptive=" + Format(nociceptiveDrive) +
            "  nociceptive-region=" + nociceptiveRegion + "/" + nociceptiveSide + "  cerebellar-error=" + Format(cerebellarErrorDrive) +
            "\n  food-nearby(gameplay)=" + Format(foodNearbyDrive) + "  food-head-contact(gameplay)=" + Format(foodContactDrive) +
            "\n  input neurons queued this tick=" + sensoryQueued +
            "\nFood cues are explicit catalog-based gameplay mappings, not measured smell/taste. Health/chemistry remain telemetry and control constraints.\nVisual directions use head-relative 2D bearing (positive CCW to R); audio/tilt use world horizontal. These are engineering projections.";

        public string DisplayMotorSummary => stopped ?
            "FLY REQUESTS: STOPPED\n  forward=0.00  yaw=0.00  backward=0.00  halt=0.00  brake=0.00  escape=0.00" :
            "FLY REQUESTS (normalized decoder channels):\n  forward=" + Format(lastCommand.FlyForward) + "  yaw=" + Format(lastCommand.FlyYaw) + "  backward=" + Format(lastCommand.FlyBackward) +
            "  halt=" + Format(lastCommand.FlyHalt) + "  brake=" + Format(lastCommand.FlyBrake) + "  escape=" + Format(lastCommand.FlyEscape) +
            "\n  jump=" + Format(lastCommand.FlyJump) + "  takeoff=" + Format(lastCommand.FlyTakeoff) + "  landing=" + Format(lastCommand.FlyLanding) +
            "  flight-power=" + Format(lastCommand.FlyFlightPower) + "  flight-yaw=" + Format(lastCommand.FlyFlightYaw) + "  wing-motor=" + Format(lastCommand.FlyWingMotor) +
            "\n  groom(antenna/head/leg/abdomen)=" + Format(lastCommand.FlyGroomAntenna) + "/" + Format(lastCommand.FlyGroomHead) + "/" + Format(lastCommand.FlyGroomLeg) + "/" + Format(lastCommand.FlyGroomAbdomen) +
            "\n  feed=" + Format(lastCommand.FlyFeed) + "  courtship=" + Format(lastCommand.FlyCourtship) + "  song=" + Format(lastCommand.FlySong) + "  song-pulse=" + Format(lastCommand.FlySongPulse) +
            "\n  leg-motor=" + Format(lastCommand.FlyLegMotor) + "  leg-asymmetry=" + Format(lastCommand.FlyLegMotorAsym) +
            "\nHUMAN MOTOR (appended populations):\n  tone=" + Format(lastCommand.PosturalTone) + "  righting(R-L)=" + Format(lastCommand.Righting) +
            "  support=" + Format(lastCommand.SupportLeft) + "/" + Format(lastCommand.SupportRight) +
            "  cerebellar=" + Format(lastCommand.CerebellarCorrection) +
            "\n  withdrawal head/core=" + Format(lastCommand.WithdrawalHead) + "/" + Format(lastCommand.WithdrawalCore) +
            "  arms=" + Format(lastCommand.WithdrawalArmLeft) + "/" + Format(lastCommand.WithdrawalArmRight) +
            "  legs=" + Format(lastCommand.WithdrawalLegLeft) + "/" + Format(lastCommand.WithdrawalLegRight) +
            "\nHUMAN CORTEX (appended populations):\n  arousal=" + Format(lastCommand.Arousal) + "  collapse=" + Format(lastCommand.Collapse) +
            "  panic=" + Format(lastCommand.Panic) + "  stagger=" + Format(lastCommand.Stagger) +
            "  thrash(arms/legs)=" + Format(lastCommand.ThrashArms) + "/" + Format(lastCommand.ThrashLegs) +
            "  crouch=" + Format(lastCommand.Crouch) + "  kick=" + Format(lastCommand.Kick) +
            "  dodge=" + Format(lastCommand.DodgeLeft) + "/" + Format(lastCommand.DodgeRight) +
            "  back-off=" + Format(lastCommand.BackOff) + "  approach=" + Format(lastCommand.Approach) +
            "\nFILTERED NEURAL READOUT (fractions):\n  forward=" + Format(forwardFilter) + "  backward=" + Format(backwardFilter) + "  turn(R-L)=" + Format(yawFilter);

        public long SimulationTick => simulationTick;
        public int FiredCount => fired.Count;
        public IReadOnlyList<int> FiredNeurons => fired;
        public int ProcessedCount => processedThisStep;
        public int DroppedCount => droppedThisStep;
        public int DecayedCount => decayedThisStep;
        public int PendingCount => pendingIds.Count;
        public int ActiveCount => active.Count;
        public bool IsStopped => stopped;
        public FlyMotorCommand LastCommand => lastCommand;

        public bool DidFire(int neuronId) => neuronId >= 0 && neuronId < potential.Length && fired.Contains(neuronId);

        public int PopulationCount(string name) => string.IsNullOrEmpty(name) ? 0 : asset.Population(name).Count;

        public int PopulationFiredCount(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            var ids = asset.Population(name);
            var count = 0;
            for (var i = 0; i < ids.Count; i++) if (fired.Contains(ids[i])) count++;
            return count;
        }

        public FlyMotorCommand Step(SensoryFrame sensory) => Step(sensory, DefaultStepSeconds, null);

        public FlyMotorCommand Step(SensoryFrame sensory, float elapsedSeconds) => Step(sensory, elapsedSeconds, null);

        public FlyMotorCommand Step(SensoryFrame sensory, float elapsedSeconds, ManualInputState? manualInput)
        {
            var command = StepInternal(sensory, elapsedSeconds, manualInput, 0, 1);
            return command ?? lastCommand;
        }

        /// <summary>
        /// Spreads one neural tick across several host frames. Each call runs
        /// one slice of the tick; the last slice returns the decoded motor
        /// command, earlier slices return null. Because spike delivery is
        /// delayed by one tick, no neuron interacts with another inside a
        /// tick, so slicing the integration and propagation ranges changes
        /// nothing about the neural values. The overload spike-budget fallback
        /// is applied per slice rather than once per tick, which bounds CPU
        /// more tightly; quiet and normal ticks are unaffected.
        /// </summary>
        internal int SimulationChunks { get; set; } = 1;

        public FlyMotorCommand? StepChunk(SensoryFrame sensory, float elapsedSeconds, ManualInputState? manualInput)
        {
            if (SimulationChunks <= 1) return Step(sensory, elapsedSeconds, manualInput);
            var chunk = chunkCursor < 0 ? 0 : chunkCursor;
            return StepInternal(sensory, elapsedSeconds, manualInput, chunk, SimulationChunks);
        }

        private FlyMotorCommand? StepInternal(SensoryFrame sensory, float elapsedSeconds, ManualInputState? manualInput, int chunk, int chunks)
        {
            if (sensory.BrainDead || (sensory.HealthValid && !sensory.Alive))
            {
                manualInput?.Deactivate();
                chunkCursor = -1;
                return Stop();
            }

            if (!sensory.HealthValid)
            {
                manualInput?.Deactivate();
                chunkCursor = -1;
                return SuspendOutput();
            }

            if (chunk == 0)
            {
                if (stopped)
                {
                    stopped = false;
                }

                simulationTick++;
                processedThisStep = 0;
                droppedThisStep = 0;
                decayedThisStep = 0;
                lightDrive = audioDrive = touchDrive = damageDrive = regionalTouchDrive = smallVisualDrive = opticRollDrive = gravityDrive = jointDrive = hotDrive = coldDrive = approachDrive = effectiveVisualThreatDrive = 0f;
                weaponCueDrive = explosiveCueDrive = muzzleCueDrive = muzzleAudioDrive = blastPressureDrive = hearingDampDrive = visionDampDrive = 0f;
                liquidTasteDrive = numbnessDrive = submergeDrive = painDrive = 0f;
                waterDepthDrive = waterSurfaceDrive = 0f;
                vestibularDrive = vestibularTurnDrive = proprioceptiveDrive = nociceptiveDrive = cerebellarErrorDrive = 0f;
                nociceptiveRegion = nociceptiveSide = 0;
                foodNearbyDrive = foodContactDrive = 0f;
                flyEscapeEvidenceSeconds = Math.Max(0f, flyEscapeEvidenceSeconds - GameElapsedSeconds(elapsedSeconds));
                sensoryQueued = 0;
                ClearFired();
                ClearPendingPair(nextPending, nextPendingIds);
                nextActive.Clear();
                ClearPriority();
                DriveSensoryPopulations(sensory, manualInput);
                DriveDopaminePopulations();
                DriveDescendingModulation();
                DriveSpontaneousActivity(sensory, elapsedSeconds);
            }

            ProcessActiveChunk(chunk, chunks);
            var last = chunk + 1 >= chunks;
            chunkCursor = last ? -1 : chunk + 1;
            if (!last) return null;
            // A target can fire after an earlier source queued it this tick.
            // Clear only those fired IDs, rather than scanning the whole queue.
            var firedCount = fired.Count;
            for (var i = 0; i < firedCount; i++)
            {
                var id = fired[i];
                // Fired targets are removed from the next queues directly, so a
                // later propagation re-queues them cleanly on the same tick.
                nextPendingIds.RevokeIfMember(id);
                nextPending[id] = 0f;
                nextActive.RevokeIfMember(id);
            }
            SwapPendingState();
            ClearPriority();
            manualInput?.FinishTick();
            // Learning consumes this tick's firing (and therefore runs after the
            // propagation phase). New weights apply from the next tick onward.
            AdvanceLearning(sensory, elapsedSeconds);

            lastCommand = BuildFlyMotorCommand(sensory, elapsedSeconds);
            return lastCommand;
        }

        private void ClearFired()
        {
            fired.Clear();
        }

        public FlyMotorCommand Stop()
        {
            if (!stopped)
            {
                chunkCursor = -1;
                Array.Clear(potential, 0, potential.Length);
                Array.Clear(refractoryUntil, 0, refractoryUntil.Length);
                ClearPendingPair(pending, pendingIds);
                active.Clear();
                ClearPriority();
                ClearScheduled();
                ClearFired();
                ClearPendingPair(nextPending, nextPendingIds);
                nextActive.Clear();
                orderedActiveCount = 0;
                simulationTick = 0;
                backlogCursor = 0;
                ClearTraces();
                stopped = true;
            }

            LastSensoryDrive = 0f;
            hasPreviousLight = false;
            previousLight = lightOnDrive = lightOffDrive = 0f;
            processedThisStep = 0;
            droppedThisStep = 0;
            decayedThisStep = 0;
            lightDrive = audioDrive = touchDrive = damageDrive = regionalTouchDrive = smallVisualDrive = opticRollDrive = gravityDrive = jointDrive = hotDrive = coldDrive = approachDrive = effectiveVisualThreatDrive = 0f;
            weaponCueDrive = explosiveCueDrive = muzzleCueDrive = muzzleAudioDrive = blastPressureDrive = hearingDampDrive = visionDampDrive = 0f;
            liquidTasteDrive = numbnessDrive = submergeDrive = painDrive = 0f;
            waterDepthDrive = waterSurfaceDrive = 0f;
            vestibularDrive = vestibularTurnDrive = proprioceptiveDrive = nociceptiveDrive = cerebellarErrorDrive = 0f;
            nociceptiveRegion = nociceptiveSide = 0;
            foodNearbyDrive = foodContactDrive = 0f;
            flyEscapeCooldown = flyEscapeQuiet = flyEscapeEvidenceSeconds = flyEscapeActive = 0f;
            flyEscapeArmed = true;
            spontaneousAccumulator = 0f;
            spontaneousTicksRemaining = 0;
            spontaneousPopulation = -1;
            spontaneousBouts = 0;
            sensoryQueued = 0;
            lastCommand = new FlyMotorCommand();
            forwardFilter = backwardFilter = yawFilter = 0f;
            ResetHumanMotorFilters();
            return lastCommand;
        }

        private FlyMotorCommand SuspendOutput()
        {
            processedThisStep = 0;
            droppedThisStep = 0;
            decayedThisStep = 0;
            ClearFired();
            LastSensoryDrive = 0f;
            sensoryQueued = 0;
            hasPreviousLight = false;
            previousLight = lightOnDrive = lightOffDrive = 0f;
            lightDrive = audioDrive = touchDrive = damageDrive = regionalTouchDrive = smallVisualDrive = opticRollDrive = gravityDrive = jointDrive = hotDrive = coldDrive = approachDrive = effectiveVisualThreatDrive = 0f;
            weaponCueDrive = explosiveCueDrive = muzzleCueDrive = muzzleAudioDrive = blastPressureDrive = hearingDampDrive = visionDampDrive = 0f;
            liquidTasteDrive = numbnessDrive = submergeDrive = painDrive = 0f;
            waterDepthDrive = waterSurfaceDrive = 0f;
            vestibularDrive = vestibularTurnDrive = proprioceptiveDrive = nociceptiveDrive = cerebellarErrorDrive = 0f;
            nociceptiveRegion = nociceptiveSide = 0;
            foodNearbyDrive = foodContactDrive = 0f;
            flyEscapeCooldown = flyEscapeQuiet = flyEscapeEvidenceSeconds = flyEscapeActive = 0f;
            flyEscapeArmed = true;
            spontaneousAccumulator = 0f;
            spontaneousTicksRemaining = 0;
            spontaneousPopulation = -1;
            spontaneousBouts = 0;
            lastCommand = new FlyMotorCommand();
            forwardFilter = backwardFilter = yawFilter = 0f;
            ResetHumanMotorFilters();
            return lastCommand;
        }

        private void ProcessActiveChunk(int chunk, int chunks)
        {
            // Integrate one slice of the active set before propagating its
            // spikes. Subthreshold inputs and residual decay must not compete
            // with outgoing-edge work. The active set is bounded by the loaded
            // graph's neuron count. Slices of one tick never interact: spike
            // delivery is delayed by a tick, so the integration order within
            // the tick does not change any value.
            var start = 0;
            var end = active.Count;
            if (chunks > 1)
            {
                var perChunk = (active.Count + chunks - 1) / chunks;
                start = chunk * perChunk;
                end = Math.Min(active.Count, start + perChunk);
            }

            orderedActiveCount = 0;
            for (var index = start; index < end; index++)
            {
                var id = active[index];
                if (simulationTick < refractoryUntil[id]) { potential[id] = 0f; continue; }
                var input = pendingIds.Contains(id) ? pending[id] : 0f;
                var updated = Clamp(potential[id] * .92f + Clamp(input, -4f, 4f), -8f, 8f);
                potential[id] = updated;
                if (input == 0f) decayedThisStep++;
                else processedThisStep++;
                if (updated >= 1f) orderedActive[orderedActiveCount++] = id;
                else if (Math.Abs(updated) > .001f) nextActive.TryAdd(id);
            }
            if (orderedActiveCount > MaxSpikesPerStep)
            {
                ProcessFairSpikeBudget();
                return;
            }

            for (var index = 0; index < orderedActiveCount; index++) PropagateSpike(orderedActive[index]);
        }

        private void ProcessFairSpikeBudget()
        {
            // Only threshold crossings need sorting and fair propagation selection.
            Array.Sort(orderedActive, 0, orderedActiveCount);
            var start = (int)(backlogCursor % orderedActiveCount);
            ClearScheduled();
            for (var index = 0; index < orderedActiveCount; index++) scheduled.TryAdd(orderedActive[index]);
            var budget = PropagatePrioritySpikes(MaxSpikesPerStep);
            var examined = 0;
            PropagateRoundRobinSpikes(start, budget, out examined);
            DropScheduledNeurons();
            ClearScheduled();

            backlogCursor = (start + examined) % orderedActiveCount;
        }

        private int PropagatePrioritySpikes(int budget)
        {
            for (var priorityIndex = 0; priorityIndex < priority.Count && budget > 0; priorityIndex++)
            {
                if (!scheduled.RevokeIfMember(priority[priorityIndex])) continue;
                PropagateSpike(priority[priorityIndex]);
                budget--;
            }

            return budget;
        }

        private void PropagateRoundRobinSpikes(int start, int budget, out int examined)
        {
            examined = 0;
            for (var index = 0; index < orderedActiveCount && budget > 0; index++)
            {
                var id = orderedActive[(start + index) % orderedActiveCount];
                examined++;
                if (!scheduled.RevokeIfMember(id)) continue;
                PropagateSpike(id);
                budget--;
            }
        }

        private void DropScheduledNeurons()
        {
            for (var scheduledIndex = 0; scheduledIndex < scheduled.Count; scheduledIndex++)
            {
                var id = scheduled[scheduledIndex];
                if (!scheduled.Contains(id)) continue;
                if (simulationTick < refractoryUntil[id]) potential[id] = 0f;
                else DropNeuron(id);
            }
        }

        private void PropagateSpike(int id)
        {
            potential[id] = 0f;
            refractoryUntil[id] = simulationTick + RefractoryTicks + 1;
            fired.TryAdd(id);
            MarkPostTrace(id);
            QueueOutgoing(id);
        }

        private void DropNeuron(int id)
        {
            droppedThisStep++;
            potential[id] = 0f;
        }

        private void AddPending(int id, float value)
        {
            pendingIds.TryAdd(id);
            pending[id] += value;
        }

        private static void ClearPendingPair(float[] values, IdSet ids)
        {
            for (var i = 0; i < ids.Count; i++) values[ids[i]] = 0f;
            ids.Clear();
        }

        private void ClearPriority()
        {
            priority.Clear();
        }

        private void AddPriority(int id)
        {
            if (!priority.TryAdd(id)) return;
            sensoryQueued++;
        }

        private void ClearScheduled()
        {
            scheduled.Clear();
        }

        private void AddScheduled(int id)
        {
            scheduled.TryAdd(id);
        }

        private void QueueOutgoing(int source)
        {
            var start = asset.OutgoingStart(source);
            var end = asset.OutgoingEnd(source);
            var sign = asset.SignAt(source);
            // Only sensory-source edges are plastic. The check is per spike, not
            // per edge, and LearnSynapse stops early while dopamine is quiet.
            var plasticSource = learningEnabled && asset.IsPlasticSource(source);
            for (var edge = start; edge < end; edge++)
            {
                var target = asset.TargetAt(edge);
                // Propagated input arrives on the next tick. Allow input on
                // the exact recovery tick; earlier input cannot be integrated.
                if (simulationTick + 1 < refractoryUntil[target]) continue;
                nextPending[target] += asset.WeightAt(edge) * sign;
                if (plasticSource) LearnSynapse(edge, target);
                // Existing pending entries already have an active target.
                // TryAdd reports first membership, so the active-set insert
                // happens only once per target (one stamp probe instead of a
                // membership probe plus an insert probe).
                if (nextPendingIds.TryAdd(target)) nextActive.TryAdd(target);
            }
        }

        private void SwapPendingState()
        {
            nextPendingIds.Compact();
            nextActive.Compact();
            var previousPending = pending;
            pending = nextPending;
            nextPending = previousPending;
            var previousPendingIds = pendingIds;
            pendingIds = nextPendingIds;
            nextPendingIds = previousPendingIds;

            var previousActive = active;
            active = nextActive;
            nextActive = previousActive;
            ClearPendingPair(nextPending, nextPendingIds);
            nextActive.Clear();
        }

        /// <summary>
        /// Ordered neuron id set backed by preallocated arrays. Membership uses
        /// a per-neuron generation stamp, so clearing costs O(1) and cleared
        /// capacity is reused without resizing or collecting. Iteration order
        /// and compaction port the previous List semantics bit for bit, because
        /// processing order feeds the spike budget and the decoders.
        /// </summary>
        private sealed class IdSet : IReadOnlyList<int>
        {
            // Membership lives in a bitmap, not a per-neuron stamp array: the
            // hot paths probe and set membership for thousands of random ids
            // per tick, and a 28 KB bitmap stays cache-resident where a
            // 728 KB stamp array thrashes.
            private readonly ulong[] bits;
            private readonly int[] data;
            private int count;

            public IdSet(int capacity)
            {
                bits = new ulong[(capacity + 63) >> 6];
                data = new int[capacity];
            }

            public int Count => count;
            public int this[int index] => data[index];

            public bool Contains(int id) => (bits[id >> 6] & (1UL << (id & 63))) != 0;

            public bool TryAdd(int id)
            {
                var mask = 1UL << (id & 63);
                if ((bits[id >> 6] & mask) != 0) return false;
                bits[id >> 6] |= mask;
                data[count] = id;
                count++;
                return true;
            }

            // Membership ends, but the stored entry survives for later cleanup
            // passes. This is the exact true/false contract of the old flag
            // checks such as RemoveScheduled and RemoveActive.
            public bool RevokeIfMember(int id)
            {
                var mask = 1UL << (id & 63);
                if ((bits[id >> 6] & mask) == 0) return false;
                bits[id >> 6] &= ~mask;
                return true;
            }

            // Backward swap-removal used by trace decay: the caller has already
            // processed this index, so the unprocessed tail moves into it.
            public void RemoveBackward(int index)
            {
                count--;
                data[index] = data[count];
            }

            public void Clear()
            {
                Array.Clear(bits, 0, bits.Length);
                count = 0;
            }

            public void Compact()
            {
                for (var i = 0; i < count;)
                {
                    if (Contains(data[i]))
                    {
                        i++;
                        continue;
                    }

                    count--;
                    data[i] = data[count];
                }
            }

            public Enumerator GetEnumerator() => new Enumerator(this);
            IEnumerator<int> IEnumerable<int>.GetEnumerator() => new Enumerator(this);
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => new Enumerator(this);

            public struct Enumerator : IEnumerator<int>
            {
                private readonly IdSet set;
                private int index;
                private int current;

                public Enumerator(IdSet set)
                {
                    this.set = set;
                    index = 0;
                    current = 0;
                }

                public int Current => current;
                object System.Collections.IEnumerator.Current => current;
                public bool MoveNext()
                {
                    if (index >= set.count) return false;
                    current = set.data[index++];
                    return true;
                }
                public void Reset() => throw new NotSupportedException();
                public void Dispose() { }
            }
        }

        private FlyMotorCommand BuildFlyMotorCommand(in SensoryFrame sensory, float elapsedSeconds)
        {
            // Reference MotorMap walking/halting populations. Fractions below are
            // latest-tick activity, not the upstream biological firing-rate decoder.
            var rawForward = WeightedMotorActivity(ForwardPopulations, forwardWeights);
            var rawBackward = MotorActivity("type:MDN");
            var rawYaw = WeightedYawActivity();
            var halt = Math.Max(MotorActivity("type:DNg60"), Math.Max(MotorActivity("type:DNg74_a"), MotorActivity("type:DNg74_b")));
            var brake = PopulationActivity("type:AN19A018");
            if (damageDrive > .05f || effectiveVisualThreatDrive > .05f || submergeDrive > .7f)
            {
                flyEscapeEvidenceSeconds = .5f;
            }
            var stopRequested = halt >= .2f || brake >= .2f;
            if (stopRequested)
            {
                forwardFilter = backwardFilter = yawFilter = 0f;
                ResetHumanMotorFilters();
                // A neural halt/brake owns the escape signal too: the brain is
                // stopping, so a decaying escape request must not leak through.
                flyEscapeActive = 0f;
            }
            else
            {
                forwardFilter = Ema(forwardFilter, rawForward, elapsedSeconds, .15f);
                backwardFilter = Ema(backwardFilter, rawBackward, elapsedSeconds, .15f);
                yawFilter = Ema(yawFilter, rawYaw, elapsedSeconds, .1f);
            }

            var command = new FlyMotorCommand();
            var dnp01Activity = FiredMotorPopulation("type:DNp01");
            PopulateFlyRequests(ref command, dnp01Activity, halt, brake);
            DecodeHumanMotor(ref command, elapsedSeconds);
            ApplySurvivalPriority(ref command, sensory, elapsedSeconds);
            command.FlyEscape = DecodeFlyEscape(elapsedSeconds, dnp01Activity);
            // Fear and startle are body-agnostic survival signals. The adapter
            // decides how a given body expresses them.
            command.FlyFear = currentFear;
            command.FlyFlinch = currentFlinch;
            command.Shutdown = shutdownState;
            return command;
        }

        private void PopulateFlyRequests(ref FlyMotorCommand command, bool dnp01Activity, float halt, float brake)
        {
            var leftLeg = MotorActivity(FlyLegPopulation, "L");
            var rightLeg = MotorActivity(FlyLegPopulation, "R");
            command.FlyForward = Signed(forwardFilter);
            command.FlyYaw = Signed(yawFilter);
            command.FlyBackward = Unit(backwardFilter);
            // Carry the same activity that made this tick halt internally.
            // Consumers can therefore apply the documented .2 threshold without
            // losing fractional DNg60/DNg74 halt requests to a diagnostic mix.
            command.FlyHalt = Unit(halt);
            command.FlyBrake = Unit(brake);
            command.FlyJump = dnp01Activity ? 1f : 0f;
            command.FlyTakeoff = WeightedMotorActivity("type:DNp11", .5f, "type:DNp02", .25f, "type:DNp04", .25f);
            command.FlyLanding = WeightedMotorActivity("type:DNp07", .5f, "type:DNp10", .5f);
            command.FlyFlightPower = MotorActivity("type:DNg02");
            command.FlyFlightYaw = Signed((MotorActivity("type:DNg02", "L") - MotorActivity("type:DNg02", "R") +
                MotorActivity("type:DNp03", "R") - MotorActivity("type:DNp03", "L")) * .5f);
            command.FlyWingMotor = MotorActivity("subclass:wm");
            command.FlyGroomAntenna = AverageMotorActivity("type:DNg62", "type:DNge078");
            command.FlyGroomHead = AverageMotorActivity("type:DNg12", "type:DNg07", "type:DNg08");
            command.FlyGroomLeg = MotorActivity("type:DNg11");
            command.FlyGroomAbdomen = MotorActivity("type:DNp29");
            command.FlyFeed = Unit(WeightedMotorActivity("type:MN9", .6f, "type:DNg67", .1f, "type:DNge080", .1f) +
                WeightedMotorActivity("type:DNge173", .1f, "type:DNge174", .1f));
            // pC1/P1 courtship neurons are central-brain intrinsic cells in
            // MaleCNS, so this explicitly selected population must not use the
            // locomotor motor-neuron filter.
            command.FlyCourtship = PopulationActivity("prefix:pC1_");
            command.FlySong = MotorActivity("type:pIP10");
            command.FlySongPulse = MotorActivity("type:pMP2");
            command.FlyLegMotor = Unit((leftLeg + rightLeg) * .5f);
            command.FlyLegMotorAsym = Signed(rightLeg - leftLeg);
        }

        // Brainstem survival loop. A real brain spends nothing on exploration,
        // grooming, feeding or social approach once it is starving for oxygen,
        // badly hurt or in shock: those programs are gated off and only the
        // reflex arc keeps the motor budget. The gains sit on top of already
        // decoded populations, so the graph still decides what the reflex is;
        // nothing here synthesizes a movement.
        private void ApplySurvivalPriority(ref FlyMotorCommand command, in SensoryFrame sensory, float elapsedSeconds)
        {
            var oxygenKnown = sensory.OxygenValid;
            var oxygen = oxygenKnown ? Unit(sensory.Oxygen) : 1f;
            var hypoxia = Unit(sensory.SubmergedHypoxia);
            // Anaerobic reserve: a brain keeps working until the supply is
            // nearly gone, then blacks out. The ramp starts well before the
            // native consciousness drop so the priority gate is already up.
            var starving = oxygenKnown ? Unit((.55f - oxygen) / .4f) : 0f;
            var survival = Math.Max(hypoxia, Math.Max(starving,
                Math.Max(Unit(sensory.Pain) * .75f, Unit(sensory.Shock) * .75f)));
            survivalFilter = Ema(survivalFilter, survival, elapsedSeconds, .15f);
            command.Survival = Unit(survivalFilter);

            var focus = 1f - survivalFilter;
            command.Approach *= focus;
            command.FlyCourtship *= focus;
            command.FlyFeed *= focus;
            command.FlyGroomAntenna *= focus;
            command.FlyGroomHead *= focus;
            command.FlyGroomLeg *= focus;
            command.FlyGroomAbdomen *= focus;

            // Gasp: a surfaced body whose oxygen reserve is spent takes one
            // sharp breath. Decoded as a short pulse for the panel and the
            // body; it is not a limb movement of its own.
            var surfaced = Unit(sensory.UnderWater) < .5f;
            var gasping = surfaced && oxygenKnown && oxygen < .8f && survivalFilter > .3f;
            gaspFilter = gasping
                ? Math.Min(1f, gaspFilter + elapsedSeconds * 4f)
                : Math.Max(0f, gaspFilter - elapsedSeconds * 2f);
            command.Gasp = Unit(gaspFilter);
        }

        // Readouts of the appended human motor populations. These are filtered
        // firing fractions of spiking motor neurons, not an animation script:
        // the withdrawal, support, tone, righting and cerebellar channels only
        // move when those populations fire, and plasticity can reshape them.
        private void DecodeHumanMotor(ref FlyMotorCommand command, float elapsedSeconds)
        {
            var extensor = MotorActivity("motor:extensor");
            var supportLeft = MotorActivity("subclass:support", "L");
            var supportRight = MotorActivity("subclass:support", "R");
            var vestibulospinalLeft = MotorActivity("subclass:vestibulospinal", "L");
            var vestibulospinalRight = MotorActivity("subclass:vestibulospinal", "R");

            posturalToneFilter = Ema(posturalToneFilter, Math.Max(extensor, (supportLeft + supportRight) * .5f), elapsedSeconds, .25f);
            supportLeftFilter = Ema(supportLeftFilter, supportLeft, elapsedSeconds, .2f);
            supportRightFilter = Ema(supportRightFilter, supportRight, elapsedSeconds, .2f);
            // Positive righting means right-side vestibulospinal dominance.
            rightingFilter = Ema(rightingFilter, vestibulospinalRight - vestibulospinalLeft, elapsedSeconds, .25f);
            cerebellarFilter = Ema(cerebellarFilter, MotorActivity("subclass:deep_nucleus"), elapsedSeconds, .3f);

            // Sensorimotor core readouts. The thalamus and the cortical
            // output are spiking populations, so they appear only as firing
            // fractions; the basal-ganglia channel reports GPi inhibition.
            thalamicRelayFilter = Ema(thalamicRelayFilter, PopulationActivity("subclass:thalamic_relay"), elapsedSeconds, .2f);
            corticalDriveFilter = Ema(corticalDriveFilter, MotorActivity("subclass:cortical_output"), elapsedSeconds, .08f);
            corticalArmLeftFilter = Ema(corticalArmLeftFilter, MotorActivity("type:HM_M1_L5_Arms_L"), elapsedSeconds, .08f);
            corticalArmRightFilter = Ema(corticalArmRightFilter, MotorActivity("type:HM_M1_L5_Arms_R"), elapsedSeconds, .08f);
            corticalLegLeftFilter = Ema(corticalLegLeftFilter, MotorActivity("type:HM_M1_L5_Legs_L"), elapsedSeconds, .08f);
            corticalLegRightFilter = Ema(corticalLegRightFilter, MotorActivity("type:HM_M1_L5_Legs_R"), elapsedSeconds, .08f);
            corticalCoreFilter = Ema(corticalCoreFilter, MotorActivity("type:HM_M1_L5_Core_L") * .5f +
                MotorActivity("type:HM_M1_L5_Core_R") * .5f, elapsedSeconds, .08f);
            corticalHeadFilter = Ema(corticalHeadFilter, MotorActivity("type:HM_M1_L5_Head_L") * .5f +
                MotorActivity("type:HM_M1_L5_Head_R") * .5f, elapsedSeconds, .08f);
            basalGangliaFilter = Ema(basalGangliaFilter, PopulationActivity("subclass:gpi"), elapsedSeconds, .2f);

            // Human cortex readouts. Arousal is the ascending activation; the
            // pain cortex output is the collapse pressure. The premotor
            // program channels are plain firing fractions of their output
            // populations; the thrash channels read the antagonist split.
            arousalFilter = Ema(arousalFilter, PopulationActivity("subclass:aras"), elapsedSeconds, .3f);
            insularFilter = Ema(insularFilter, PopulationActivity("subclass:insular_output"), elapsedSeconds, .3f);
            panicFilter = Ema(panicFilter, PopulationActivity("subclass:pm_output_thrash"), elapsedSeconds, .1f);
            staggerFilter = Ema(staggerFilter, PopulationActivity("subclass:pm_output_stagger"), elapsedSeconds, .1f);
            crouchFilter = Ema(crouchFilter, PopulationActivity("subclass:pm_output_crouch"), elapsedSeconds, .1f);
            kickFilter = Ema(kickFilter, PopulationActivity("subclass:pm_output_kick"), elapsedSeconds, .1f);
            dodgeLeftFilter = Ema(dodgeLeftFilter, PopulationActivity("subclass:pm_output_dodge_l"), elapsedSeconds, .1f);
            dodgeRightFilter = Ema(dodgeRightFilter, PopulationActivity("subclass:pm_output_dodge_r"), elapsedSeconds, .1f);
            backOffFilter = Ema(backOffFilter, PopulationActivity("subclass:pm_output_backoff"), elapsedSeconds, .1f);
            approachFilter = Ema(approachFilter, PopulationActivity("subclass:pfc_wm_approach"), elapsedSeconds, .2f);
            thrashArmsFilter = Ema(thrashArmsFilter,
                (MotorActivity("type:HM_M1_FLEX_Arms_L") + MotorActivity("type:HM_M1_FLEX_Arms_R") +
                 MotorActivity("type:HM_M1_EXT_Arms_L") + MotorActivity("type:HM_M1_EXT_Arms_R")) * .25f, elapsedSeconds, .08f);
            thrashLegsFilter = Ema(thrashLegsFilter,
                (MotorActivity("type:HM_M1_FLEX_Legs_L") + MotorActivity("type:HM_M1_FLEX_Legs_R") +
                 MotorActivity("type:HM_M1_EXT_Legs_L") + MotorActivity("type:HM_M1_EXT_Legs_R")) * .25f, elapsedSeconds, .08f);
            // Spinal swim oscillator output. Flex and extend are the two
            // phases of one half-centre; this readout reports both firing
            // fractions (and their difference only as telemetry), so the body
            // projection can flex while the oscillator is in the flex phase
            // and extend in the other. No schedule is synthesized here.
            swimFlexFilter = Ema(swimFlexFilter, PopulationActivity("subclass:swim_flex_output"), elapsedSeconds, .12f);
            swimExtendFilter = Ema(swimExtendFilter, PopulationActivity("subclass:swim_extend_output"), elapsedSeconds, .12f);

            withdrawalHeadFilter = Ema(withdrawalHeadFilter, PopulationActivity("subclass:withdrawal_head"), elapsedSeconds, .08f);
            withdrawalCoreFilter = Ema(withdrawalCoreFilter, PopulationActivity("subclass:withdrawal_core"), elapsedSeconds, .08f);
            withdrawalArmLeftFilter = Ema(withdrawalArmLeftFilter, PopulationActivity("subclass:withdrawal_arms", "L"), elapsedSeconds, .08f);
            withdrawalArmRightFilter = Ema(withdrawalArmRightFilter, PopulationActivity("subclass:withdrawal_arms", "R"), elapsedSeconds, .08f);
            withdrawalLegLeftFilter = Ema(withdrawalLegLeftFilter, PopulationActivity("subclass:withdrawal_legs", "L"), elapsedSeconds, .08f);
            withdrawalLegRightFilter = Ema(withdrawalLegRightFilter, PopulationActivity("subclass:withdrawal_legs", "R"), elapsedSeconds, .08f);

            command.PosturalTone = Unit(posturalToneFilter);
            command.Righting = Signed(rightingFilter);
            command.SupportLeft = Unit(supportLeftFilter);
            command.SupportRight = Unit(supportRightFilter);
            command.CerebellarCorrection = Unit(cerebellarFilter);
            command.ThalamicRelay = Unit(thalamicRelayFilter);
            command.CorticalDrive = Unit(corticalDriveFilter);
            command.CorticalArmLeft = Unit(corticalArmLeftFilter * (1f - PopulationActivity("type:HM_BG_GPI_Arms_L")));
            command.CorticalArmRight = Unit(corticalArmRightFilter * (1f - PopulationActivity("type:HM_BG_GPI_Arms_R")));
            command.CorticalLegLeft = Unit(corticalLegLeftFilter * (1f - PopulationActivity("type:HM_BG_GPI_Legs_L")));
            command.CorticalLegRight = Unit(corticalLegRightFilter * (1f - PopulationActivity("type:HM_BG_GPI_Legs_R")));
            command.CorticalCore = Unit(corticalCoreFilter * (1f - (PopulationActivity("type:HM_BG_GPI_Core_L") + PopulationActivity("type:HM_BG_GPI_Core_R")) * .5f));
            command.CorticalHead = Unit(corticalHeadFilter * (1f - (PopulationActivity("type:HM_BG_GPI_Head_L") + PopulationActivity("type:HM_BG_GPI_Head_R")) * .5f));
            command.BasalGangliaInhibition = Unit(basalGangliaFilter);
            command.Arousal = Unit(arousalFilter);
            // Duty-cycle normalization: the pain cortex fires sparse tonic
            // spikes at ~1/6 of the tick duty, so the readout is scaled to a
            // full 0..1 pressure. Collapse is the pressure times the missing
            // arousal: the brain falls limp only when pain silences it.
            command.Collapse = Unit(insularFilter * 6f * (1f - arousalFilter));
            command.Panic = Unit(panicFilter);
            command.Stagger = Unit(staggerFilter);
            command.ThrashArms = Unit(thrashArmsFilter);
            command.ThrashLegs = Unit(thrashLegsFilter);
            command.Crouch = Unit(crouchFilter);
            command.Kick = Unit(kickFilter);
            command.DodgeLeft = Unit(dodgeLeftFilter);
            command.DodgeRight = Unit(dodgeRightFilter);
            command.BackOff = Unit(backOffFilter);
            command.Approach = Unit(approachFilter);
            command.SwimFlex = Unit(swimFlexFilter);
            command.SwimExtend = Unit(swimExtendFilter);
            command.SwimBalance = Signed(swimFlexFilter - swimExtendFilter);
            command.WithdrawalHead = Unit(withdrawalHeadFilter);
            command.WithdrawalCore = Unit(withdrawalCoreFilter);
            command.WithdrawalArmLeft = Unit(withdrawalArmLeftFilter);
            command.WithdrawalArmRight = Unit(withdrawalArmRightFilter);
            command.WithdrawalLegLeft = Unit(withdrawalLegLeftFilter);
            command.WithdrawalLegRight = Unit(withdrawalLegRightFilter);
        }

        private void ResetHumanMotorFilters()
        {
            posturalToneFilter = rightingFilter = supportLeftFilter = supportRightFilter = cerebellarFilter = 0f;
            withdrawalHeadFilter = withdrawalCoreFilter = 0f;
            withdrawalArmLeftFilter = withdrawalArmRightFilter = 0f;
            withdrawalLegLeftFilter = withdrawalLegRightFilter = 0f;
            thalamicRelayFilter = corticalDriveFilter = 0f;
            corticalArmLeftFilter = corticalArmRightFilter = 0f;
            corticalLegLeftFilter = corticalLegRightFilter = 0f;
            corticalCoreFilter = corticalHeadFilter = 0f;
            basalGangliaFilter = 0f;
            swimFlexFilter = swimExtendFilter = 0f;
            arousalFilter = insularFilter = collapseFilter = panicFilter = staggerFilter = 0f;
            thrashArmsFilter = thrashLegsFilter = crouchFilter = kickFilter = 0f;
            survivalFilter = gaspFilter = 0f;
            dodgeLeftFilter = dodgeRightFilter = backOffFilter = approachFilter = 0f;
        }

        private float WeightedMotorActivity(string first, float firstWeight, string second, float secondWeight)
        {
            return Unit(MotorActivity(first) * firstWeight + MotorActivity(second) * secondWeight);
        }
        private float WeightedMotorActivity(string first, float firstWeight, string second, float secondWeight,
            string third, float thirdWeight)
        {
            return Unit(MotorActivity(first) * firstWeight + MotorActivity(second) * secondWeight + MotorActivity(third) * thirdWeight);
        }

        private float AverageMotorActivity(string first, string second) =>
            (MotorActivity(first) + MotorActivity(second)) * .5f;

        private float AverageMotorActivity(string first, string second, string third) =>
            (MotorActivity(first) + MotorActivity(second) + MotorActivity(third)) / 3f;


        private bool FiredMotorPopulation(string population)
        {
            var ids = asset.Population(population);
            for (var i = 0; i < ids.Count; i++)
            {
                if (fired.Contains(ids[i]) && IsMotorNeuron(ids[i])) return true;
            }

            return false;
        }

        private float DecodeFlyEscape(float elapsedSeconds, bool dnp01Activity)
        {
            const float RefractorySeconds = 1.5f;
            const float RearmQuietSeconds = .25f;
            // A single DNp01 spike is a momentary event; the escape request must
            // persist long enough for the native walking gate to act. Instead of
            // a scripted adapter burst, the brain emits a continuous request that
            // decays with its own time constant.
            const float EscapeDecayTauSeconds = .3f;
            var seconds = GameElapsedSeconds(elapsedSeconds);
            flyEscapeCooldown = Math.Max(0f, flyEscapeCooldown - seconds);
            if (dnp01Activity)
            {
                flyEscapeQuiet = 0f;
                if (flyEscapeEvidenceSeconds > 0f && flyEscapeArmed && flyEscapeCooldown <= 0f)
                {
                    flyEscapeArmed = false;
                    flyEscapeCooldown = RefractorySeconds;
                    flyEscapeActive = 1f;
                    return 1f;
                }
            }
            else
            {
                flyEscapeQuiet = Math.Min(RearmQuietSeconds, flyEscapeQuiet + seconds);
                if (flyEscapeCooldown <= 0f && flyEscapeQuiet >= RearmQuietSeconds)
                {
                    flyEscapeArmed = true;
                }
            }

            flyEscapeActive *= (float)Math.Exp(-seconds / EscapeDecayTauSeconds);
            if (flyEscapeActive < .01f) flyEscapeActive = 0f;
            return flyEscapeActive;
        }


        private static float GameElapsedSeconds(float value) => IsFinite(value) && value > 0f ? value : DefaultStepSeconds;
        private static float SmoothingElapsedSeconds(float value) => Clamp(GameElapsedSeconds(value), 0f, .25f);
        private static float Ema(float prior, float target, float elapsedSeconds, float tauSeconds)
        {
            var alpha = 1f - (float)Math.Exp(-SmoothingElapsedSeconds(elapsedSeconds) / tauSeconds);
            return prior + alpha * (target - prior);
        }

        private float PopulationActivity(string population, string? side = null, bool motorOnly = false)
        {
            var ids = asset.Population(population);
            var count = 0;
            var firing = 0;
            foreach (var id in ids)
            {
                if (side != null && asset.SideAt(id) != side) continue;
                if (motorOnly && !IsMotorNeuron(id)) continue;
                count++;
                if (fired.Contains(id)) firing++;
            }
            return count == 0 ? 0f : (float)firing / count;
        }

        private float MotorActivity(string population, string? side = null) => PopulationActivity(population, side, true);

        private bool IsMotorNeuron(int id)
        {
            var superclass = asset.SuperclassAt(id);
            return superclass == "descending_neuron" || superclass == "vnc_motor" || superclass == "cb_motor" ||
                superclass == "human_motor";
        }

        private void DriveSpontaneousActivity(SensoryFrame sensory, float elapsedSeconds)
        {
            if (!spontaneousEnabled) return;
            var dt = SmoothingElapsedSeconds(elapsedSeconds);
            if (dt <= 0f) return;
            var conscious = !sensory.ConsciousnessValid || Unit(sensory.Consciousness) > .5f;
            var alive = sensory.Alive && !sensory.BrainDead && conscious;
            var down = Unit(sensory.Fall) > .5f ||
                (sensory.TiltValid && Math.Abs(Signed(sensory.SignedTilt)) > .55f);
            var threat = Math.Max(Unit(sensory.DamageEvent),
                Math.Max(Unit(sensory.Projectile), Math.Max(Unit(sensory.Fire), Math.Max(Unit(sensory.Pain),
                Math.Max(Unit(sensory.VisualApproach), Unit(sensory.Lava))))));
            // A dead or deeply unconscious body does not generate exploration.
            // Acute threat suppresses it too, so ongoing activity cannot fight
            // a decoded escape; the escape itself still comes from the motor
            // populations, not from this source.
            if (!alive || down || threat >= .1f)
            {
                spontaneousTicksRemaining = 0;
                return;
            }

            if (spontaneousTicksRemaining > 0)
            {
                if (spontaneousPopulation >= 0)
                    Drive(SpontaneousPopulations[spontaneousPopulation], SpontaneousAmplitude, spontaneousDirection);
                spontaneousTicksRemaining--;
                return;
            }

            // Poisson-like ongoing activity: no fixed interval and no fixed
            // bout duration. The accumulator only converts elapsed time into a
            // probability of one short event; the graph decides the rest.
            spontaneousAccumulator += dt * SpontaneousEventsPerSecond;
            if (spontaneousAccumulator < 1f) return;
            spontaneousAccumulator -= 1f;

            var hash = NextSpontaneousHash();
            spontaneousPopulation = (int)(hash % (uint)SpontaneousPopulations.Length);
            spontaneousDirection = ((hash >> 8) % 3u) - 1f;
            spontaneousTicksRemaining = 1 + (int)((hash >> 24) & 0x1u);
            spontaneousBouts++;
            Drive(SpontaneousPopulations[spontaneousPopulation], SpontaneousAmplitude, spontaneousDirection);
        }

        private uint NextSpontaneousHash()
        {
            var x = (uint)simulationTick * 747796405u + 2891336453u;
            x = ((x >> (int)((x >> 28) + 4)) ^ x) * 277803737u;
            return (x >> 22) ^ x;
        }

        private void DriveSensoryPopulations(SensoryFrame sensory, ManualInputState? manualInput)
        {
            var effectiveTotal = 0f;
            var lightValid = PrepareSensoryDrives(sensory);
            effectiveTotal += DriveLightChannels(sensory, manualInput);
            effectiveTotal += DriveTouchChannels(sensory, manualInput);
            effectiveTotal += DriveBodyChannels(sensory, manualInput);
            effectiveTotal += DriveHumanMotorChannels(sensory, manualInput);
            effectiveTotal += DriveVisualChannels(sensory, manualInput);
            opticRollDrive = ResolveOpticRoll(sensory, lightValid);
            effectiveTotal += DriveChannel(manualInput, ManualInputChannel.OpticRoll, opticRollDrive, 0f);
            LastSensoryDrive = Unit(effectiveTotal);
        }

        private bool PrepareSensoryDrives(SensoryFrame sensory)
        {
            var lightValid = sensory.LightValid && IsFinite(sensory.Light);
            lightDrive = lightValid ? Unit(sensory.Light) : 0f;
            var lightChange = lightValid && hasPreviousLight ? lightDrive - previousLight : 0f;
            lightOnDrive = Unit(lightChange);
            lightOffDrive = Unit(-lightChange);
            previousLight = lightDrive;
            hasPreviousLight = lightValid;
            weaponCueDrive = Unit(sensory.WeaponCue);
            explosiveCueDrive = Unit(sensory.ExplosiveCue);
            muzzleCueDrive = Unit(sensory.MuzzleCue);
            muzzleAudioDrive = Unit(sensory.MuzzleAudio);
            blastPressureDrive = Unit(sensory.BlastPressure);
            // Water pressure is a mechanosensory event, like blast wind: it
            // reaches the tactile populations and lets the graph learn to
            // react to submersion instead of only shutting down. It is routed
            // through the touch populations, so an internal state without a
            // receptor route stays telemetry.
            submergeDrive = (asset.Population("input:touch-other").Count > 0 || asset.Population("input:tactile").Count > 0)
                ? Math.Max(Unit(sensory.UnderWater), Unit(sensory.SubmergedHypoxia) * .7f)
                : 0f;
            hearingDampDrive = Unit(sensory.HearingDamp);
            visionDampDrive = Unit(sensory.VisionDamp);
            // Vertical water geometry. Depth and the floating surface state are
            // measured at the head by the adapter; they reach their own
            // afferent tiers so the graph can learn what each predicts. No
            // receptor route means no drive.
            waterDepthDrive = sensory.WaterDepthValid ? Unit(sensory.WaterDepth) : 0f;
            waterSurfaceDrive = sensory.WaterDepthValid ? Unit(sensory.WaterSurface) : 0f;
            // Pain is a nociceptive signal that sensitizes (gain up to 2.5) and
            // decays over minutes. It reaches the touch populations as a
            // regional drive, so the brain learns where it hurts. Without a
            // touch route it stays telemetry.
            painDrive = (asset.Population("input:touch-other").Count > 0 || asset.Population("input:tactile").Count > 0)
                ? Unit(sensory.Pain) * painSensitivity
                : 0f;
            if (painDrive < 0f) painDrive = 0f;
            if (painDrive > 1f) painDrive = 1f;
            // Shutdown decode: near-death hypoxia from submersion, collapse
            // only from the inescapable sensor, freeze from a sustained but
            // escapable pain. Mid-drowning (partial hypoxia) no longer decodes
            // a freeze: the cortex owns the panic-thrash and its exhaustion,
            // so the body keeps moving until the brain silences it. Uses raw
            // sensory state so the decode is independent of whether a
            // receptor population is available.
            // Oxygen blackout: the brain keeps operating on its anaerobic
            // reserve until the supply is nearly gone, then it goes under,
            // whether or not the head is still below the surface.
            var oxygenCritical = sensory.OxygenValid && Unit(sensory.Oxygen) < .12f;
            if (sensory.SubmergedHypoxia > .85f || oxygenCritical) shutdownState = 3;
            else if (sensory.Inescapable && (Unit(sensory.Pain) > .5f || Unit(sensory.DamageEvent) > .3f || Unit(sensory.Fire) > .5f)) shutdownState = 2;
            else if (Unit(sensory.Pain) > .7f) shutdownState = 1;
            else shutdownState = 0;
            // Injected liquids arrive as one gustatory event. The category is
            // intensity-coded; the meaning is learned from the body state that
            // follows (pain drop = relief, health drop = poison). No category
            // name reaches a behavior branch. Without a gustatory population
            // the exposure stays telemetry: an internal state must not count
            // as delivered sensory drive when no receptor route exists.
            liquidTasteDrive = asset.Population("input:liquid").Count > 0 || asset.Population("class:gustatory").Count > 0
                ? Unit(Math.Max(
                    Unit(sensory.LiquidHazard),
                    Math.Max(Unit(sensory.LiquidPainkiller) * .6f,
                    Math.Max(Unit(sensory.LiquidHealing) * .5f,
                    Math.Max(Unit(sensory.LiquidStimulation) * .4f,
                    Math.Max(Unit(sensory.LiquidSedation) * .3f, Unit(sensory.LiquidOther) * .2f))))))
                : 0f;
            // Numbing agents (painkiller, numbing poison) reduce mechanosensation
            // body-wide. This is sensory adaptation, not a behavior gate.
            numbnessDrive = Unit(sensory.Numbness);
            // Muzzle/ordnance transients are forced into the existing auditory
            // channel even when the AudioSource scan misses the effect object.
            audioDrive = sensory.SoundSpectrumValid ? Math.Max(Unit(sensory.SoundHigh), Unit(sensory.SoundLow) * .7f) : Unit(sensory.Sound);
            audioDrive = Math.Max(audioDrive, Math.Max(muzzleAudioDrive, blastPressureDrive * .9f));
            // Temporary threshold shift after a blast: adaptation, not a
            // behaviour gate, and it recovers in the sensor.
            audioDrive *= 1f - .85f * hearingDampDrive;
            // The blast wind is a whole-body mechanosensory event.
            touchDrive = Math.Max(Unit(Unit(sensory.Impact) + Unit(sensory.Vibration) * .35f), sensory.RegionalTouchValid ? 0f : Unit(Unit(sensory.Touch) * .15f + Unit(sensory.PhysicalContact) * .15f));
            touchDrive = Math.Max(touchDrive, Math.Max(blastPressureDrive, submergeDrive * .55f));
            // A blast flash and a blinking fuse lamp are real light edges.
            lightOnDrive = Math.Max(lightOnDrive, Unit(sensory.BlastFlash));
            lightOnDrive = Math.Max(lightOnDrive, Unit(sensory.ExplosiveBlinkOn) * .6f);
            lightOffDrive = Math.Max(lightOffDrive, Unit(sensory.ExplosiveBlinkOff) * .6f);
            // Blast wind is a real mechanical pressure stimulus; the ventral
            // gravity/mechanosensory channel is the closest existing encoder.
            // It is unsigned here, because the blast direction is carried by
            // the visual feature channel instead of a fake tilt sign.
            gravityDrive = Math.Max(sensory.TiltValid ? Math.Abs(Signed(sensory.SignedTilt)) : 0f, blastPressureDrive * .85f);
            var jointPosition = sensory.JointSensingValid ? Unit(sensory.JointPosition) : 0f;
            var jointMotion = sensory.JointSensingValid ? Unit(sensory.JointMotion) : 0f;
            var jointLoad = sensory.JointSensingValid ? Unit(sensory.NeuralJointLoad) : 0f;
            jointDrive = Math.Max(jointPosition, Math.Max(jointMotion, jointLoad));
            hotDrive = Math.Max(Unit(sensory.Heat), Unit(sensory.AmbientHeat));
            coldDrive = Math.Max(Unit(sensory.Cold), Unit(sensory.AmbientCold));
            approachDrive = sensory.VisualGeometryValid ? 0f : Unit(sensory.VisualApproach);
            var damage = Unit(sensory.DamageEvent);
            var damagePower = (float)Math.Pow(damage / .2f, 1.5);
            damageDrive = Unit(2f * damagePower / (1f + damagePower));
            regionalTouchDrive = sensory.RegionalTouchValid ? Math.Max(Math.Max(Unit(sensory.TouchHead), Unit(sensory.TouchArms)), Math.Max(Unit(sensory.TouchLegs), Unit(sensory.TouchCore))) * .15f : 0f;
            return lightValid;
        }

        private float DriveLightChannels(SensoryFrame sensory, ManualInputState? manualInput)
        {
            var total = DriveChannel(manualInput, ManualInputChannel.Light, lightDrive, 0f);
            total += DriveChannel(manualInput, ManualInputChannel.LightOn, lightOnDrive, 0f);
            total += DriveChannel(manualInput, ManualInputChannel.LightOff, lightOffDrive, 0f);
            var direction = sensory.SoundDirectionValid ? Signed(sensory.SoundDirection) : 0f;
            // A gunshot carries its own direction even when no AudioSource is
            // found; use it when the muzzle transient dominates the channel.
            if (sensory.MuzzleAudioValid && muzzleAudioDrive >= .5f * audioDrive)
                direction = sensory.MuzzleDirection;
            total += DriveChannel(manualInput, ManualInputChannel.Auditory, audioDrive, direction);
            // Low and high spectral bands reach their own auditory-cortex
            // afferents. Direction is not lateralized here: the adapter's
            // spectrum is a whole-scene measurement, so both sides receive
            // the same band energy and A1 decides what it predicts.
            var lowBand = sensory.SoundSpectrumValid ? Unit(sensory.SoundLow) : Unit(sensory.Sound) * .7f;
            var highBand = sensory.SoundSpectrumValid ? Unit(sensory.SoundHigh) : Unit(sensory.Sound);
            lowBand *= 1f - .85f * hearingDampDrive;
            highBand *= 1f - .85f * hearingDampDrive;
            if (lowBand > .001f) DriveHumanTiers("input:audition-low", 2, lowBand, lowBand);
            if (highBand > .001f) DriveHumanTiers("input:audition-high", 2, highBand, highBand);
            return total;
        }

        private float DriveTouchChannels(SensoryFrame sensory, ManualInputState? manualInput)
        {
            var total = 0f;
            // Numbing reduces the felt strength of whole-body contact; injury
            // and pain channels keep their own route. Pain adds a regional
            // touch drive so the brain learns where it hurts: the four
            // regional channels correspond to head/arms/legs/core.
            var broadTouch = Math.Max(touchDrive, damageDrive) * (1f - .75f * numbnessDrive);
            broadTouch = Math.Max(broadTouch, painDrive * (1f - .75f * numbnessDrive));
            var regionalPainHead = sensory.PainSourceValid && sensory.PainRegion == 0 ? painDrive * (1f - .75f * numbnessDrive) : 0f;
            var regionalPainArms = sensory.PainSourceValid && sensory.PainRegion == 1 ? painDrive * (1f - .75f * numbnessDrive) : 0f;
            var regionalPainLegs = sensory.PainSourceValid && sensory.PainRegion == 2 ? painDrive * (1f - .75f * numbnessDrive) : 0f;
            var regionalPainCore = sensory.PainSourceValid && sensory.PainRegion == 3 ? painDrive * (1f - .75f * numbnessDrive) : 0f;
            var hasRegionalTargets = asset.Population("input:touch-head").Count != 0 || asset.Population("input:touch-arms").Count != 0;
            if (!hasRegionalTargets) return DriveChannel(manualInput, ManualInputChannel.TouchOther, broadTouch, 0f);
            total += DriveChannel(manualInput, ManualInputChannel.TouchHead, Math.Max(broadTouch, Math.Max(RegionalTouch(sensory.TouchHead, sensory.RegionalTouchValid), regionalPainHead)), 0f);
            total += DriveChannel(manualInput, ManualInputChannel.TouchArms, Math.Max(broadTouch, Math.Max(RegionalTouch(sensory.TouchArms, sensory.RegionalTouchValid), regionalPainArms)), 0f);
            total += DriveChannel(manualInput, ManualInputChannel.TouchLegs, Math.Max(broadTouch, Math.Max(RegionalTouch(sensory.TouchLegs, sensory.RegionalTouchValid), regionalPainLegs)), 0f);
            total += DriveChannel(manualInput, ManualInputChannel.TouchCore, Math.Max(broadTouch, Math.Max(RegionalTouch(sensory.TouchCore, sensory.RegionalTouchValid), regionalPainCore)), 0f);
            return total + DriveChannel(manualInput, ManualInputChannel.TouchOther, broadTouch, 0f);
        }

        private float DriveBodyChannels(SensoryFrame sensory, ManualInputState? manualInput)
        {
            var total = DriveChannel(manualInput, ManualInputChannel.Gravity, gravityDrive, sensory.TiltValid ? Signed(sensory.SignedTilt) : 0f);
            total += DriveChannel(manualInput, ManualInputChannel.JointPosition, sensory.JointSensingValid ? Unit(sensory.JointPosition) : 0f, 0f);
            total += DriveChannel(manualInput, ManualInputChannel.JointMotion, sensory.JointSensingValid ? Unit(sensory.JointMotion) : 0f, 0f);
            total += DriveChannel(manualInput, ManualInputChannel.JointLoad, sensory.JointSensingValid ? Unit(sensory.NeuralJointLoad) : 0f, 0f);
            total += DriveChannel(manualInput, ManualInputChannel.Warm, hotDrive, 0f);
            total += DriveChannel(manualInput, ManualInputChannel.Cool, coldDrive, 0f);
            foodNearbyDrive = sensory.FoodCuesValid ? Unit(sensory.FoodNearbyCue) : 0f;
            foodContactDrive = sensory.FoodCuesValid ? Unit(sensory.FoodContactCue) : 0f;
            total += DriveChannel(manualInput, ManualInputChannel.FoodNearby, foodNearbyDrive, 0f);
            total += DriveChannel(manualInput, ManualInputChannel.FoodContact, foodContactDrive, 0f);
            return total + DriveChannel(manualInput, ManualInputChannel.Liquid, liquidTasteDrive, 0f);
        }

        // Appended human motor-control afferents. Each drive is a normalized
        // encoder amplitude; DriveHumanTiers turns it into a recruitment code
        // over the new spiking populations. No consumer of these values makes
        // a movement decision: the graph does, through its own spiking tissue.
        private float DriveHumanMotorChannels(SensoryFrame sensory, ManualInputState? manualInput)
        {
            var total = 0f;

            // Otolith organs sense sustained head tilt and vertical fall. A
            // lateral sign excites the ipsilateral population; without a sign
            // both sides co-contract, which is how postural tone appears.
            var tilt = sensory.TiltValid ? Signed(sensory.SignedTilt) : 0f;
            var fall = Unit(sensory.Fall) * .5f;
            vestibularDrive = Math.Max(Math.Abs(tilt), fall);
            var tiltDirection = Math.Abs(tilt) >= fall ? Math.Sign(tilt) : 0f;
            SplitHumanSides(vestibularDrive, tiltDirection, out var otolithLeft, out var otolithRight);
            total += DriveHumanTier(manualInput, ManualInputChannel.Vestibular, "input:vestibular", 4,
                otolithLeft, otolithRight, vestibularDrive);

            // Semicircular canals sense body angular velocity. Positive native
            // angular velocity (counter-clockwise in the game's 2D plane)
            // excites the left canal population. This sign is a stated sensor
            // convention, not a scripted turn.
            var turn = sensory.AngularVelocityValid ? Signed(-sensory.AngularVelocity / 180f) : 0f;
            vestibularTurnDrive = Math.Abs(turn);
            SplitHumanSides(vestibularTurnDrive, Math.Sign(turn), out var canalLeft, out var canalRight);
            total += DriveHumanTier(manualInput, ManualInputChannel.VestibularTurn, "input:vestibular-turn", 2,
                canalLeft, canalRight, vestibularTurnDrive);

            // Muscle spindles and Golgi tendon organs, per side when the
            // adapter can tell which limb carries the load.
            var hasSideJoints = sensory.SideJointSensingValid;
            var positionLeft = hasSideJoints ? Unit(sensory.JointPositionLeft) : Unit(sensory.JointPosition);
            var positionRight = hasSideJoints ? Unit(sensory.JointPositionRight) : Unit(sensory.JointPosition);
            var loadLeft = hasSideJoints ? Unit(sensory.JointLoadLeft) : Unit(sensory.NeuralJointLoad);
            var loadRight = hasSideJoints ? Unit(sensory.JointLoadRight) : Unit(sensory.NeuralJointLoad);
            var proprioLeft = Math.Max(positionLeft, loadLeft);
            var proprioRight = Math.Max(positionRight, loadRight);
            proprioceptiveDrive = Math.Max(proprioLeft, proprioRight);
            total += DriveHumanTier(manualInput, ManualInputChannel.Proprioceptive, "input:proprioceptive", 2,
                proprioLeft, proprioRight, proprioceptiveDrive);

            // Nociceptors. A localized injury drives only its own region and
            // side; an unlocalized pain state drives all regions bilaterally.
            nociceptiveDrive = Unit(Math.Max(Unit(sensory.Pain), Unit(sensory.DamageEvent) * 2f));
            nociceptiveRegion = sensory.NociceptiveRegion;
            nociceptiveSide = sensory.NociceptiveSide;
            total += DriveHumanNociception(manualInput);

            // Inferior olive climbing-fibre error: commanded versus achieved
            // movement. Bilateral, because the mismatch is a body-wide signal
            // and the cerebellar module itself decides which side to correct.
            cerebellarErrorDrive = Unit(sensory.CerebellarError);
            total += DriveHumanTier(manualInput, ManualInputChannel.CerebellarError, "input:cerebellar-error", 2,
                cerebellarErrorDrive, cerebellarErrorDrive, cerebellarErrorDrive);

            // Classified visual cues for the human cortex: people, objects and
            // projectiles each get a distinct afferent channel. The class is a
            // sensor encoder; the brain learns what each class means.
            if (sensory.PersonCueValid && Unit(sensory.PersonCue) > .001f)
            {
                SplitHumanSides(Unit(sensory.PersonCue), Signed(sensory.PersonBearingDegrees / 90f), out var personLeft, out var personRight);
                DriveHumanTiers("input:person", 2, personLeft, personRight);
            }

            if (sensory.ObjectCueValid && Unit(sensory.ObjectCue) > .001f)
            {
                SplitHumanSides(Unit(sensory.ObjectCue), Signed(sensory.ObjectBearingDegrees / 90f), out var objectLeft, out var objectRight);
                DriveHumanTiers("input:object", 2, objectLeft, objectRight);
            }

            if (sensory.ProjectileCueValid && Unit(sensory.ProjectileApproach) > .001f)
            {
                SplitHumanSides(Unit(sensory.ProjectileApproach), Signed(sensory.ProjectileBearingDegrees / 90f), out var projectileLeft, out var projectileRight);
                DriveHumanTiers("input:projectile", 2, projectileLeft, projectileRight);
            }

            if (sensory.CliffCueValid && Unit(sensory.CliffCue) > .001f)
            {
                SplitHumanSides(Unit(sensory.CliffCue), Signed(sensory.CliffBearingDegrees / 90f), out var cliffLeft, out var cliffRight);
                DriveHumanTiers("input:cliff", 1, cliffLeft, cliffRight);
                if (Unit(sensory.CliffNear) > .001f)
                {
                    SplitHumanSides(Unit(sensory.CliffNear), Signed(sensory.CliffBearingDegrees / 90f), out var cliffNearLeft, out var cliffNearRight);
                    DriveHumanTiers("input:cliff", 2, cliffNearLeft, cliffNearRight);
                }
            }

            if (sensory.RegionalJointValid)
            {
                DriveHumanTiers("input:joint-angle:arms", 2, Unit(sensory.JointAngleArmsLeft), Unit(sensory.JointAngleArmsRight));
                DriveHumanTiers("input:joint-angle:legs", 2, Unit(sensory.JointAngleLegsLeft), Unit(sensory.JointAngleLegsRight));
                DriveHumanTiers("input:joint-angle:core", 2, Unit(sensory.JointAngleCore), Unit(sensory.JointAngleCore));
                DriveHumanTiers("input:joint-angle:head", 2, Unit(sensory.JointAngleHead), Unit(sensory.JointAngleHead));
            }

            if (sensory.GripValid)
            {
                DriveHumanTiers("input:grip", 1, Unit(sensory.GripLeft), Unit(sensory.GripRight));
            }

            // Water pressure and hypoxia: the panic and the exhaustion that
            // ends it. Both are body-wide, bilateral drives.
            var submerge = Unit(sensory.UnderWater);
            if (submerge > .001f)
            {
                DriveHumanTiers("input:submerge", 1, submerge, submerge);
            }

            var hypoxia = Unit(sensory.SubmergedHypoxia);
            if (hypoxia > .001f)
            {
                // Scaled so severe hypoxia recruits both afferent tiers.
                DriveHumanTiers("input:hypoxia", 2, hypoxia * 1.25f, hypoxia * 1.25f);
            }

            // Head depth below the surface and the floating (head-clear)
            // state. The first says how far the body is from air; the second
            // says the body is already there. Both are bilateral geometry.
            if (waterDepthDrive > .001f)
            {
                DriveHumanTiers("input:water-depth", 2, waterDepthDrive, waterDepthDrive);
            }

            if (waterSurfaceDrive > .001f)
            {
                DriveHumanTiers("input:surface", 2, waterSurfaceDrive, waterSurfaceDrive);
            }

            return total;
        }

        private void DriveDopaminePopulations()
        {
            // The new basal-ganglia dopamine channels are spiking tissue, not a
            // scalar. The teacher's phasic dopamine is converted into a burst
            // or a dip population; the striatal tissue above then decides what
            // that means. One-tick delay is intentional, as with every drive.
            var burst = Unit(dopamine);
            var dip = Unit(-dopamine);
            if (burst > .001f)
            {
                Drive("type:HM_DA_BURST_L", burst, 0f);
                Drive("type:HM_DA_BURST_R", burst, 0f);
            }

            if (dip > .001f)
            {
                Drive("type:HM_DA_DIP_L", dip, 0f);
                Drive("type:HM_DA_DIP_R", dip, 0f);
            }
        }

        private float DriveHumanNociception(ManualInputState? manualInput)
        {
            var descriptor = ManualInputCatalog.For(ManualInputChannel.Nociceptive);
            var available = asset.Population("input:nociceptive").Count > 0;
            var effective = manualInput == null
                ? nociceptiveDrive
                : manualInput.Resolve(ManualInputChannel.Nociceptive, nociceptiveDrive, 0f, available);
            if (effective <= .001f) return 0f;

            var manual = manualInput != null && manualInput.OverrideEnabled && manualInput.IsSelected(ManualInputChannel.Nociceptive);
            if (manual)
            {
                // The manual panel exposes one nociceptive channel; a selected
                // override therefore drives every region. The direction slider
                // still selects the side.
                var direction = manualInput!.GetReading(ManualInputChannel.Nociceptive).EffectiveDirection;
                SplitHumanSides(effective, direction, out var left, out var right);
                for (var region = 0; region < NociceptiveRegions.Length; region++)
                    DriveHumanTiers("input:nociceptive:" + NociceptiveRegions[region], 3, left, right);
                return effective;
            }

            if (manualInput != null && manualInput.Mode == ManualInputMode.ManualOnly) return 0f;

            var regionName = nociceptiveRegion >= 0 && nociceptiveRegion < NociceptiveRegions.Length
                ? NociceptiveRegions[nociceptiveRegion]
                : null;
            if (regionName == null)
            {
                for (var region = 0; region < NociceptiveRegions.Length; region++)
                    DriveHumanTiers("input:nociceptive:" + NociceptiveRegions[region], 3, effective, effective);
                return effective;
            }

            var both = nociceptiveSide != 1 && nociceptiveSide != 2;
            var leftDrive = both || nociceptiveSide == 1 ? effective : 0f;
            var rightDrive = both || nociceptiveSide == 2 ? effective : 0f;
            DriveHumanTiers("input:nociceptive:" + regionName, 3, leftDrive, rightDrive);
            return effective;
        }

        private static readonly string[] NociceptiveRegions = ["Head", "Arms", "Legs", "Core"];

        // Thermometer-code recruitment: crossing tier K recruits that tier's
        // afferents, and each recruited afferent receives a fixed amplitude.
        // Firing rate is then decided by the spiking graph, not by this code.
        private float DriveHumanTier(ManualInputState? manualInput, ManualInputChannel channel, string bucket,
            int tiers, float leftLive, float rightLive, float live)
        {
            var available = asset.Population(bucket).Count > 0;
            var effective = manualInput == null
                ? Unit(live)
                : manualInput.Resolve(channel, Unit(live), 0f, available);
            if (effective <= .001f) return 0f;

            if (manualInput != null && manualInput.OverrideEnabled)
            {
                if (manualInput.IsSelected(channel))
                {
                    var direction = manualInput.GetReading(channel).EffectiveDirection;
                    SplitHumanSides(effective, direction, out var left, out var right);
                    DriveHumanTiers(bucket, tiers, left, right);
                }
                else if (manualInput.Mode == ManualInputMode.Mixed)
                {
                    DriveHumanTiers(bucket, tiers, leftLive, rightLive);
                }

                return effective;
            }

            DriveHumanTiers(bucket, tiers, leftLive, rightLive);
            return effective;
        }

        private void DriveHumanTiers(string bucket, int tiers, float left, float right)
        {
            if (left < .001f && right < .001f) return;
            for (var tier = 1; tier <= tiers; tier++)
            {
                var threshold = (float)tier / (tiers + 1);
                if (left >= threshold) DriveSide(bucket + ":t" + tier, HumanTierAmplitude, "L");
                if (right >= threshold) DriveSide(bucket + ":t" + tier, HumanTierAmplitude, "R");
            }
        }

        private const float HumanTierAmplitude = .9f;

        private static void SplitHumanSides(float amplitude, float direction, out float left, out float right)
        {
            amplitude = Unit(amplitude);
            var signed = Signed(direction);
            left = signed > 0f ? amplitude * (1f - signed) : amplitude;
            right = signed < 0f ? amplitude * (1f + signed) : amplitude;
        }

        private float DriveVisualChannels(SensoryFrame sensory, ManualInputState? manualInput)
        {
            var expansion = new VisualFeatureInput();
            var looming = new VisualFeatureInput();
            var small = new VisualFeatureInput();
            // Flash adaptation attenuates the visual feature encoders, not the
            // geometry or the ambient light reading.
            var visualGain = 1f - .75f * visionDampDrive;
            if (sensory.VisualFieldValid)
            {
                for (var band = 0; band < 5; band++)
                {
                    var view = sensory.ViewAt(band);
                    if (view.Observed && Unit(view.Strength) > 0f && IsFinite(view.BearingDegrees) && Math.Abs(view.BearingDegrees) <= 90f)
                    {
                        view.Strength *= visualGain;
                        AddVisualFeatures(view, Signed(view.BearingDegrees / 90f), ref expansion, ref looming, ref small);
                    }
                }
            }
            else
            {
                var direction = sensory.VisionHeadBearingValid ? Signed(sensory.VisionHeadBearingDegrees / 90f) : 0f;
                AddVisualFeatures(new VisualObservation { Strength = sensory.Vision * visualGain, Approach = sensory.VisualApproach, GeometryValid = sensory.VisualGeometryValid, AngularSize = sensory.VisualAngularSize, Expansion = sensory.VisualExpansion, AngularSpeed = sensory.VisualAngularSpeed }, direction, ref expansion, ref looming, ref small);
            }

            // P1 engineered threat features. A firearm/explosive is a small,
            // compact visual object, so it enters LC11/LC18 through the same
            // small-moving encoder as any other object. No dedicated "gun"
            // neuron and no direct escape wiring: the learned association with
            // damage/muzzle/blast is what gives the pattern meaning.
            var weaponDirection = sensory.WeaponCueValid ? Signed(sensory.WeaponBearingDegrees / 90f) : 0f;
            small.Add(weaponCueDrive * visualGain, weaponDirection);
            // A barrel pointed at the body is a weak, sub-threshold LC4 bias.
            // Keep it below the escape-evidence gate (.05) so the sight alone
            // cannot hardwire flight; only the learned path can recruit it.
            if (sensory.WeaponCueValid && sensory.WeaponAim > .5f)
                expansion.Add(weaponCueDrive * sensory.WeaponAim * .03f * visualGain, weaponDirection);
            var explosiveDirection = sensory.ExplosiveCueValid ? Signed(sensory.ExplosiveBearingDegrees / 90f) : 0f;
            small.Add(explosiveCueDrive * .85f * visualGain, explosiveDirection);
            // A muzzle flash is a genuine rapid expansion; a blast fireball is
            // an even larger one. These are phasic event features.
            var muzzleDirection = sensory.MuzzleCueValid ? Signed(sensory.MuzzleBearingDegrees / 90f) : 0f;
            expansion.Add(muzzleCueDrive * .7f * visualGain, muzzleDirection);
            looming.Add(muzzleCueDrive * .85f * visualGain, muzzleDirection);
            var blastDirection = sensory.BlastCueValid ? sensory.BlastDirection : 0f;
            expansion.Add(blastPressureDrive * .6f, blastDirection);
            looming.Add(blastPressureDrive * .9f, blastDirection);
            smallVisualDrive = small.Amplitude;
            approachDrive = Math.Max(expansion.Amplitude, looming.Amplitude);
            var effectiveExpansion = DriveChannel(manualInput, ManualInputChannel.ExpandingVisual, expansion.Amplitude, expansion.Direction);
            var effectiveLooming = DriveChannel(manualInput, ManualInputChannel.LoomingVisual, looming.Amplitude, looming.Direction);
            // Escape qualification must reflect the same resolved visual
            // channels that are injected into the neural graph. Keep the
            // unmodified approach drive above for native-world diagnostics.
            effectiveVisualThreatDrive = Math.Max(effectiveExpansion, effectiveLooming);
            return effectiveExpansion + effectiveLooming + DriveChannel(manualInput, ManualInputChannel.SmallMovingVisual, small.Amplitude, small.Direction);
        }

        private static float RegionalTouch(float value, bool available) => available ? Unit(value) * .15f : 0f;

        private float ResolveOpticRoll(SensoryFrame sensory, bool lightValid)
        {
            if (!lightValid || lightDrive <= 0f || !sensory.AngularVelocityValid || !IsFinite(sensory.AngularVelocity)) return 0f;
            return Math.Abs(sensory.AngularVelocity) / (Math.Abs(sensory.AngularVelocity) + 300f) * lightDrive;
        }

        private struct VisualFeatureInput
        {
            private float left, right;
            public readonly float Amplitude => Math.Max(left, right);
            public float Direction => Amplitude > 0f ? (right - left) / Amplitude : 0f;
            public void Add(float amplitude, float direction)
            {
                amplitude = Unit(amplitude);
                // Max pooling keeps additional colliders from multiplying drive
                // while preserving simultaneous features on both neural sides.
                left = Math.Max(left, amplitude * (1f - Math.Max(0f, direction)));
                right = Math.Max(right, amplitude * (1f + Math.Min(0f, direction)));
            }
        }

        private static void AddVisualFeatures(VisualObservation view, float direction,
            ref VisualFeatureInput expansionInput, ref VisualFeatureInput loomingInput, ref VisualFeatureInput smallInput)
        {
            if (!view.GeometryValid)
            {
                expansionInput.Add(view.Approach, direction);
                loomingInput.Add(view.Approach, direction);
                return;
            }
            var vision = Unit(view.Strength);
            if (vision <= 0f || !IsFinite(view.Expansion) || !IsFinite(view.AngularSize) || !IsFinite(view.AngularSpeed) ||
                view.AngularSize <= 0f || view.AngularSize > 180f || view.AngularSpeed < 0f) return;
            var expansion = Math.Max(0f, view.Expansion);
            var z = (view.AngularSize - 60f) / 25f;
            expansionInput.Add(expansion / (expansion + 200f) * vision, direction);
            loomingInput.Add(expansion > 0f ? (float)Math.Exp(-.5f * z * z) * vision : 0f, direction);
            smallInput.Add(view.AngularSize < 15f && view.AngularSpeed > 5f ?
                view.AngularSpeed / (view.AngularSpeed + 100f) * vision : 0f, direction);
        }

        private float LastSensoryDrive { get; set; }

        private float DriveChannel(ManualInputState? manualInput, ManualInputChannel channel, float live, float direction)
        {
            var descriptor = ManualInputCatalog.For(channel);
            var primaryAvailable = false;
            for (var i = 0; i < descriptor.Targets.Length; i++)
            {
                if (asset.Population(descriptor.Targets[i]).Count > 0)
                {
                    primaryAvailable = true;
                    break;
                }
            }

            var fallbackTarget = descriptor.FallbackTarget;
            var fallbackAvailable = !primaryAvailable && fallbackTarget != null && asset.Population(fallbackTarget).Count > 0;
            var effective = manualInput == null ? Unit(live) : manualInput.Resolve(channel, live, direction, primaryAvailable || fallbackAvailable);
            var effectiveDirection = manualInput == null ? direction : manualInput.GetReading(channel).EffectiveDirection;
            if (effective <= .001f || (!primaryAvailable && !fallbackAvailable)) return effective;

            if (primaryAvailable)
            {
                for (var i = 0; i < descriptor.Targets.Length; i++) Drive(descriptor.Targets[i], effective, effectiveDirection);
            }
            else if (fallbackTarget != null)
            {
                Drive(fallbackTarget, effective, effectiveDirection);
            }

            return effective;
        }

        private void Drive(string population, float value, float direction = 0f)
        {
            value = Unit(value);
            if (value <= .001f) return;
            var ids = asset.Population(population);
            // All annotated members are eligible; a first-N cutoff systematically
            // favored lower IDs and could omit one side of a population.
            for (var i = 0; i < ids.Count; i++)
            {
                var id = ids[i];
                var side = asset.SideAt(id);
                var gain = SideGain(side, direction);
                Enqueue(id, value * gain);
            }
        }

        // Side-addressed drive for the appended human circuits, where each
        // side is recruited independently instead of through one signed
        // direction. Membership and eligibility are otherwise identical.
        private void DriveSide(string population, float value, string side)
        {
            value = Unit(value);
            if (value <= .001f) return;
            var ids = asset.Population(population);
            for (var i = 0; i < ids.Count; i++)
            {
                var id = ids[i];
                if (asset.SideAt(id) != side) continue;
                Enqueue(id, value);
            }
        }

        private void Enqueue(int id, float input)
        {
            if (input <= .001f) return;
            if (simulationTick < refractoryUntil[id]) return;
            AddPending(id, input);
            active.TryAdd(id);
            AddPriority(id);
        }

        private static float Unit(float value) => IsFinite(value) ? Clamp(value, 0f, 1f) : 0f;
        private static float Signed(float value) => IsFinite(value) ? Clamp(value, -1f, 1f) : 0f;
        private static float Clamp(float value, float minimum, float maximum) => Math.Max(minimum, Math.Min(maximum, value));
        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static float SideGain(string side, float direction)
        {
            if (side == "L") return 1f - Math.Max(0f, direction);
            if (side == "R") return 1f + Math.Min(0f, direction);
            return 1f;
        }
        private static string Format(float value) => value.ToString("0.00", CultureInfo.InvariantCulture);
    }
}
