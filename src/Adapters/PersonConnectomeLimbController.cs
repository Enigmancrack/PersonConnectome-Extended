using System;
using UnityEngine;

namespace Mod.Adapters
{
    internal sealed class PersonConnectomeLimbController
    {
        private enum LimbRole
        {
            Other,
            Head,
            Core,
            Arm,
            Hand,
            Leg,
            Foot
        }

        private enum LimbSide
        {
            Center,
            Left,
            Right
        }

        private readonly LimbBehaviour limb;
        private readonly Transform root;
        private readonly LimbRole role;
        private readonly LimbSide side;
        private readonly OwnedRegenerationRate bloodRate = new();
        private readonly OwnedRegenerationRate limbRate = new();

        public PersonConnectomeLimbController(LimbBehaviour limb, Transform root)
        {
            this.limb = limb;
            this.root = root;
            role = ClassifyRole(limb);
            side = ClassifySide(limb, root);
        }

        public bool IsConfigured => limb != null;

        // Neural somatotopy exported to the adapter's nociceptive sensing.
        // 0 = centre/unknown, 1 = left, 2 = right.
        internal int NeuralSide => side == LimbSide.Left ? 1 : side == LimbSide.Right ? 2 : 0;
        // 0 = head, 1 = arms, 2 = legs, 3 = core, -1 = unknown. Matches the
        // SensoryFrame nociceptive region convention.
        internal int NeuralRegion => role switch
        {
            LimbRole.Head => 0,
            LimbRole.Arm or LimbRole.Hand => 1,
            LimbRole.Leg or LimbRole.Foot => 2,
            LimbRole.Core => 3,
            _ => -1
        };

        // People Playground can clear IsCapable across the entire person for
        // global states such as submersion. It is not a reliable per-limb motor
        // gate, so nonterminal control uses only local joint/damage evidence.
        public bool CanDrive => limb != null && !HasLocalMotorFailure();

        public string? DiagnosticSummary
        {
            get
            {
                if (limb == null) return "missing-limb";

                if (!limb.HasJoint) return limb.name + ":no-joint";
                var failure = LocalMotorFailure();
                if (failure != null) return limb.name + ":" + failure;
                return null;
            }
        }

        public bool Apply(PersonMotorCommand command, float degreesPerSecond = 30f, float influenceScale = 1f)
        {
            if (limb == null || !CanDrive)
            {
                Stop();
                return false;
            }

            var speed = ResolveSpeed(command);
            if (float.IsNaN(speed) || float.IsInfinity(speed) || float.IsNaN(degreesPerSecond) || float.IsInfinity(degreesPerSecond))
            {
                Stop();
                return false;
            }
            // InfluenceMotorSpeed consumes JointMotor2D.motorSpeed (degrees/s),
            // not a normalized amplitude. Strength and torque remain native.
            var targetSpeed = Mathf.Clamp(speed, -1f, 1f) * Mathf.Clamp(degreesPerSecond, 0f, 120f);
            var influence = ResolveInfluence(command) * (float.IsNaN(influenceScale) || float.IsInfinity(influenceScale) ? 1f : Mathf.Clamp01(influenceScale));
            if (limb.HasJoint) limb.InfluenceMotorSpeed(targetSpeed, Mathf.Clamp01(influence));
            ApplyGrip(command);
            return limb.HasJoint;
        }

        /// <summary>
        /// People Playground animates the active ragdoll pose into joint motors
        /// during its own fixed update. In water that pose is Swimming, written
        /// with a .5 influence, which erases a neural command issued at .15-.3
        /// and makes the body look like an unmodified human. Clearing the
        /// limb's pose membership stops that native animation from writing, so
        /// the connectome keeps the motors; the flag is restored from the live
        /// pose as soon as the brain stops owning the body. This changes who
        /// writes the joint target, never which target the brain asks for.
        /// </summary>
        public void SetNativePoseDriven(bool driven)
        {
            if (limb == null) return;
            if (!driven)
            {
                limb.IsActiveInCurrentPose = false;
                return;
            }

            var pose = limb.Person != null ? limb.Person.ActivePose : null;
            if (pose != null && pose.AngleDictionary != null)
            {
                limb.IsActiveInCurrentPose = pose.AngleDictionary.ContainsKey(limb);
            }
        }

        public void Stop()
        {
            if (limb == null)
            {
                return;
            }

            if (limb.HasJoint)
            {
                // The game interpolates toward the target; full influence is required
                // to clear an old command, even when the limb has become incapable.
                limb.InfluenceMotorSpeed(0f, 1f);
            }

            var grip = limb.GripBehaviour;
            grip?.DropObject();
            RestoreChemistry();
        }

        /// <summary>
        /// Restores chemistry without writing a joint target, so native pose
        /// and balance assists keep full control of the limb.
        /// </summary>
        public void StopNative()
        {
            if (limb == null) return;
            RestoreChemistry();
        }

        /// <summary>
        /// Clears only this limb's commanded joint target. Neural halt and
        /// brake requests use this rather than <see cref="Stop"/> so they do
        /// not take ownership of a held object or alter chemistry.
        /// </summary>
        public bool ClearMotorTarget()
        {
            if (limb == null || !limb.HasJoint)
            {
                return false;
            }

            // As with Stop(), full influence is necessary to clear an old
            // target in one physics update instead of blending toward zero.
            limb.InfluenceMotorSpeed(0f, 1f);
            return true;
        }

        private float ResolveSpeed(PersonMotorCommand command)
        {
            var speed = 0f;
            switch (role)
            {
                case LimbRole.Head:
                    speed = command.Head + command.WithdrawalHead * .6f;
                    break;
                case LimbRole.Core:
                    speed = command.Core + command.Righting * .5f + command.WithdrawalCore * .5f;
                    break;
                case LimbRole.Arm:
                case LimbRole.Hand:
                    speed = SideValue(command.LeftArm, command.RightArm) +
                        SideValue(command.WithdrawalArmLeft, command.WithdrawalArmRight) * .7f;
                    break;
                case LimbRole.Leg:
                case LimbRole.Foot:
                    speed = SideValue(command.LeftLeg, command.RightLeg) +
                        SideValue(command.WithdrawalLegLeft, command.WithdrawalLegRight) * .7f;
                    break;
                default:
                    speed = command.Core;
                    break;
            }

            // The cerebellar channel is a gain correction learned from
            // commanded-versus-achieved mismatch; it never creates a request.
            speed *= 1f + .3f * Mathf.Clamp01(command.CerebellarCorrection);
            return Mathf.Clamp(speed, -1f, 1f);
        }

        private float SideValue(float left, float right)
        {
            switch (side)
            {
                case LimbSide.Left:
                    return left;
                case LimbSide.Right:
                    return right;
                default:
                    return (left + right) * .5f;
            }
        }

        private float ResolveInfluence(PersonMotorCommand command)
        {
            var tone = Mathf.Clamp01(command.PosturalTone);
            switch (role)
            {
                case LimbRole.Arm:
                case LimbRole.Hand:
                    return .22f * (1f + .3f * tone + .6f * Mathf.Clamp01(SideValue(command.CorticalArmLeft, command.CorticalArmRight)));
                case LimbRole.Leg:
                case LimbRole.Foot:
                    return .3f * (1f + .6f * Mathf.Clamp01(SideValue(command.SupportLeft, command.SupportRight)) +
                        .6f * Mathf.Clamp01(SideValue(command.CorticalLegLeft, command.CorticalLegRight)));
                case LimbRole.Head:
                    return .18f * (1f + .3f * tone + .6f * Mathf.Clamp01(command.CorticalHead));
                case LimbRole.Core:
                    return .18f * (1f + .5f * tone + .6f * Mathf.Clamp01(command.CorticalCore));
                default:
                    return .15f;
            }
        }

        private void ApplyGrip(PersonMotorCommand command)
        {
            var grip = limb.GripBehaviour;
            if (grip == null)
            {
                return;
            }

            var request = command.ReachGrab;
            if (side == LimbSide.Left)
            {
                request = command.LeftGrip;
            }
            else if (side == LimbSide.Right)
            {
                request = command.RightGrip;
            }
            // Zero is an unowned channel: the brain has no validated grasp
            // mapping, so a healthy controlled person keeps its current grip.
            // Stop() remains the explicit release path for terminal/disabled state.
            if (float.IsNaN(request) || float.IsInfinity(request) || request < .7f)
            {
                return;
            }

            if (!grip.isHolding)
            {
                grip.Use(default(ActivationPropagation));
            }
        }

        private static LimbRole ClassifyRole(LimbBehaviour limb)
        {
            if (limb == null)
            {
                return LimbRole.Other;
            }

            var name = limb.name ?? String.Empty;
            if (ContainsAny(name, "hand", "finger", "thumb", "palm", "wrist"))
            {
                return LimbRole.Hand;
            }

            if (ContainsAny(name, "foot", "toe", "ankle"))
            {
                return LimbRole.Foot;
            }

            if (ContainsAny(name, "upperarm", "lowerarm", "forearm", "arm", "elbow"))
            {
                return LimbRole.Arm;
            }

            if (ContainsAny(name, "upperleg", "lowerleg", "thigh", "leg", "knee"))
            {
                return LimbRole.Leg;
            }

            if (ContainsAny(name, "head", "neck", "brain", "skull") || limb.HasBrain)
            {
                return LimbRole.Head;
            }

            if (ContainsAny(name, "body", "chest", "torso", "pelvis", "hip", "stomach", "waist"))
            {
                return LimbRole.Core;
            }

            return LimbRole.Other;
        }

        private static LimbSide ClassifySide(LimbBehaviour limb, Transform root)
        {
            if (limb == null)
            {
                return LimbSide.Center;
            }

            // Front/back is an explicit game-plane convention, not human anatomy.
            // Inspect the hierarchy too: stock arm/leg groups can carry the side name.
            for (var node = limb.transform; node != null && node != root; node = node.parent)
            {
                if (Contains(node.name, "left")) return LimbSide.Left;
                if (Contains(node.name, "right")) return LimbSide.Right;
            }
            for (var node = limb.transform; node != null && node != root; node = node.parent)
            {
                if (Contains(node.name, "front")) return LimbSide.Right;
                if (Contains(node.name, "back")) return LimbSide.Left;
            }
            // Horizontal location is not anatomical side in a side-on ragdoll.
            // Unknown naming deliberately receives the average of the two channels.
            return LimbSide.Center;
        }

        public void ApplyChemistry(PersonMotorCommand command, bool enabled, float elapsedSeconds = .05f)
        {
            if (limb == null) return;
            if (!enabled || !CanDrive)
            {
                RestoreChemistry();
                return;
            }
            var heal = FiniteUnit(command.Heal);
            var circulation = limb.CirculationBehaviour;
            circulation?.BloodRegenerationPerSecond = bloodRate.Apply(circulation.BloodRegenerationPerSecond, heal);
            limb.RegenerationSpeed = limbRate.Apply(limb.RegenerationSpeed, heal);
            var physical = limb.PhysicalBehaviour;
            var extinguish = FiniteUnit(command.Extinguish);
            if (physical != null && extinguish > .01f)
                physical.BurnIntensity = Mathf.Max(0f, physical.BurnIntensity - extinguish * ElapsedSeconds(elapsedSeconds));
        }

        private void RestoreChemistry()
        {
            if (limb == null) return;
            var circulation = limb.CirculationBehaviour;
            circulation?.BloodRegenerationPerSecond = bloodRate.Restore(circulation.BloodRegenerationPerSecond);
            limb.RegenerationSpeed = limbRate.Restore(limb.RegenerationSpeed);
        }

        private bool HasLocalMotorFailure()
        {
            return !limb.HasJoint || LocalMotorFailure() != null;
        }

        private string? LocalMotorFailure()
        {
            if (limb == null) return "missing-limb";
            return StructuralFailure() ?? HealthFailure() ?? StatusFailure();
        }

        private string? StructuralFailure()
        {
            if (root == null || (limb.transform != root && !limb.transform.IsChildOf(root))) return "detached";
            if (!limb.HasJoint) return "no-joint";
            if (limb.Broken || limb.CurrentlyShattered != 0) return "broken";
            return limb.IsDismembered ? "dismembered" : null;
        }

        private string? HealthFailure()
        {
            if (!IsFinite(limb.Health) || !IsFinite(limb.InitialHealth) || limb.InitialHealth <= 0f) return "invalid-health";
            return limb.Health <= 0f ? "dead-limb" : null;
        }

        private string? StatusFailure()
        {
            var physical = limb.PhysicalBehaviour;
            if (physical != null && physical.isDisintegrated) return "disintegrated";
            if (limb.IsParalysed) return "paralysed";
            var circulation = limb.CirculationBehaviour;
            if (circulation == null) return "unknown-circulation";
            return circulation.IsDisconnected || !circulation.HasCirculation ? "disconnected" : null;
        }

        private static float FiniteUnit(float value) => float.IsNaN(value) || float.IsInfinity(value) ? 0f : Mathf.Clamp01(value);

        private static float ElapsedSeconds(float value) => IsFinite(value) && value > 0f ? Mathf.Clamp(value, 0f, 1f) : .05f;

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        // Undo only our own last assignment. A newer game/other-mod write wins.
        private sealed class OwnedRegenerationRate
        {
            private const float FloatTolerance = .0001f;
            private bool owns;
            private float baseline, last;
            public float Apply(float current, float requested)
            {
                if (owns && !ApproximatelyEqual(current, last)) owns = false;
                if (requested <= 0f) return Restore(current);
                if (!owns) baseline = current;
                last = Mathf.Max(baseline, requested);
                owns = last > baseline;
                return last;
            }
            public float Restore(float current)
            {
                var restored = owns && ApproximatelyEqual(current, last) ? baseline : current;
                owns = false;
                return restored;
            }

            private static bool ApproximatelyEqual(float left, float right) => Math.Abs(left - right) <= FloatTolerance;
        }

        private static bool ContainsAny(string value, params string[] parts)
        {
            return Array.Exists(parts, part => Contains(value, part));
        }

        private static bool Contains(string value, string part)
        {
            return !String.IsNullOrEmpty(part) && value.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
