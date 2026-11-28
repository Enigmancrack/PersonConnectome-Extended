using System;
using Mod.Core;
using UnityEngine;

namespace Mod.Adapters
{
    /// <summary>
    /// Person-specific request consumed by the People Playground limb and
    /// physiology implementation. It is kept in the adapter layer because its
    /// fields describe a substituted human body, not fly behaviour.
    /// </summary>
    internal struct PersonMotorCommand
    {
        public float Walk, LeftArm, RightArm, LeftLeg, RightLeg, Core, Head;
        public float ReachGrab, LeftGrip, RightGrip;
        public float Freeze, Heal, Stimulate, Calm, Extinguish;
        // Appended human motor readouts. Withdrawal is an ipsilateral flexion
        // request; support is per-side extensor tone; righting is signed
        // (positive = right-side vestibulospinal dominance) and cerebellar is a
        // gain correction, not a movement source of its own.
        public float PosturalTone, Righting, CerebellarCorrection;
        public float SupportLeft, SupportRight;
        public float WithdrawalHead, WithdrawalCore;
        public float WithdrawalArmLeft, WithdrawalArmRight, WithdrawalLegLeft, WithdrawalLegRight;
        // Sensorimotor core cortical readouts, projected onto the substituted
        // body as directionless recruitment (influence/stiffness), not as a
        // choreographed joint angle.
        public float ThalamicRelay, CorticalDrive, BasalGangliaInhibition;
        public float CorticalArmLeft, CorticalArmRight, CorticalLegLeft, CorticalLegRight, CorticalCore, CorticalHead;
        // Human cortex readouts projected onto the body. Collapse is the
        // pain-cortex overwhelm that turns the body limp; the program
        // channels are decoded premotor outputs.
        public float Arousal, Collapse, Panic, Stagger;
        public float ThrashArms, ThrashLegs, Crouch, Kick, DodgeLeft, DodgeRight, BackOff, Approach;
        // Spinal swim half-centre phases. Flex/extend are the two phases of
        // one oscillator; they are not left/right limbs and not a gait timer.
        public float SwimFlex, SwimExtend, SwimBalance;
        // Brainstem survival priority (0..1, gates non-survival programs) and
        // the post-drowning gasp pulse.
        public float Survival, Gasp;
        // Learned shutdown: 0 = none, 1 = freeze, 2 = collapse, 3 = hypoxia.
        // Maps to a body-wide motor stop; the state is decoded by the brain.
        public int Shutdown;
        // A fly halt/brake owns joint-target clearing, but not the person's
        // grip or chemistry policy. Keeping this separate from Freeze avoids
        // turning a partial neural halt into sedation or object release.
        public bool MotionStopRequested;
    }

    /// <summary>
    /// Translates shared neural output into the controls exposed by a People
    /// Playground person. Keeping this here avoids leaking person-joint policy
    /// into lifecycle wiring or other body adapters.
    /// </summary>
    internal sealed class PeoplePlaygroundPersonMotorMapper
    {
        private const float DefaultStepSeconds = .05f;
        private const float MotorChangePerSecond = 8f;
        // FlyForward, FlyBackward, and FlyYaw are decoder-level requests. The
        // LIF brain already applies their neural EMA, so this mapper must not
        // smooth them a second time or treat them as raw population activity.
        // Backward has a higher entry threshold because MDN is sparse, while
        // its release threshold matches the forward request hysteresis.
        private const float BackwardEntryThreshold = .2f;
        // The neural forward channel is a latest-tick population fraction, so
        // a weak but real request sits far below 1. A low entry threshold lets
        // an exploratory forward volley become actual steps instead of being
        // discarded; release is lower still so the walk does not chatter.
        private const float ForwardEntryThreshold = .04f;
        private const float LocomotionReleaseThreshold = .02f;
        private float forwardFilter;
        private float backwardFilter;
        private float yawFilter;
        private float leftLegFilter;
        private float rightLegFilter;
        private float locomotionDwell;
        private int escapeWalkDirection;
        private int locomotionMode;
        private PersonMotorCommand lastCommand;

        // Kept for small pure mapper tests. Runtime code owns one mapper per
        // person so filtering, locomotion hysteresis, and escape bursts are
        // never shared across spawned bodies.
        public static PersonMotorCommand Map(FlyMotorCommand command)
        {
            return new PeoplePlaygroundPersonMotorMapper().Map(command, new SensoryFrame
            {
                HealthValid = true,
                Alive = true,
                ConsciousnessValid = true,
                Consciousness = 1f
            }, DefaultStepSeconds);
        }

        public PersonMotorCommand Map(FlyMotorCommand command, SensoryFrame frame, float elapsedSeconds)
        {
            var forward = Unit(command.FlyForward);
            var backward = Unit(command.FlyBackward);
            var halt = Mathf.Max(Unit(command.FlyHalt), Unit(command.FlyBrake));
            var wing = Unit(command.FlyWingMotor);
            var asymmetry = Signed(command.FlyLegMotorAsym);
            var jump = Unit(command.FlyJump);
            var takeoff = Unit(command.FlyTakeoff);
            var landing = Unit(command.FlyLanding);
            var flightPower = Unit(command.FlyFlightPower);
            var flightYaw = Signed(command.FlyFlightYaw);

            var freeze = Mathf.Clamp01(Unit(frame.Unconscious) + Unit(frame.LiquidSedation));
            var smoothingElapsed = SmoothingElapsedSeconds(elapsedSeconds);
            var timerElapsed = TimerElapsedSeconds(elapsedSeconds);
            var stopRequested = halt >= .2f;
            var movementPermitted = IsMovementPermitted(frame, freeze);

            if (!movementPermitted || stopRequested)
            {
                ResetMotion();
                // A neural halt owns only the requested joint targets.  Do not
                // encode it as physical freeze: Freeze routes through the
                // person safety stop, which also releases grips and restores
                // chemistry.  Actual unconsciousness/sedation remains in the
                // sampled body state and therefore still takes that path.
                lastCommand = BodyState(frame, freeze);
                lastCommand.MotionStopRequested = stopRequested;
                return lastCommand;
            }

            // The brain's FlyEscape is a continuous request that decays on its
            // own; the mapper reads it directly instead of owning a scripted
            // burst timer.
            var escape = Unit(command.FlyEscape);
            if (escape > 0f)
            {
                escapeWalkDirection = IsBackwardEntry(backward) || locomotionMode < 0 ? -1 : 1;
            }

            // These are named filters for telemetry/backward-compatible
            // locomotion state, but their values are owned by the brain's
            // decoder contract rather than a second adapter EMA.
            forwardFilter = forward;
            backwardFilter = backward;
            yawFilter = Signed(command.FlyYaw);
            // Per-side leg drive is reconstructed from the two neural channels
            // the connectome publishes (mean and asymmetry). No gait phase,
            // swing/stance schedule or walk-derived leg formula is applied
            // here: the native body animation owns the walking cycle.
            var leftLeg = Unit(command.FlyLegMotor - asymmetry * .5f);
            var rightLeg = Unit(command.FlyLegMotor + asymmetry * .5f);
            leftLegFilter = Ema(leftLegFilter, leftLeg, smoothingElapsed, .15f);
            rightLegFilter = Ema(rightLegFilter, rightLeg, smoothingElapsed, .15f);
            UpdateLocomotion(backward, timerElapsed);

            var walk = ResolveWalk(escape);
            var requested = BodyState(frame, freeze);
            // In water the spinal half-centre owns the stroke. Flex and
            // extend are phases of one oscillator, so both limbs flex in the
            // flex phase and extend in the other; the alternation is between
            // phases, not between left and right. The walking cycle is
            // meaningless in water, so the native walk request is dropped
            // there. The phase values come only from the CPG populations; this
            // block never synthesizes a stroke schedule.
            var swimFlex = Unit(command.SwimFlex);
            var swimExtend = Unit(command.SwimExtend);
            var swimming = frame.UnderWater > .5f &&
                (frame.WaterDepth > .05f || frame.WaterSurface > .5f || !frame.WaterDepthValid);
            // In water the spinal flex/extend phases own the stroke. The
            // gain is higher than on land because the limbs must overcome
            // drag; the alternation is between phases, not left/right.
            var swimStroke = Signed((swimFlex - swimExtend) * 1f);
            requested.Walk = swimming ? 0f : walk + Signed(command.CorticalDrive) * .4f - Unit(command.BackOff) * .5f;
            // Limb targets are direct neural readouts. The cortical channels
            // (M1 layer 5) are now part of the motor command, so a body part
            // the connectome drives actually moves, instead of only changing
            // stiffness. The fly channels remain the baseline; the cortex adds
            // to them rather than replacing them.
            requested.LeftArm = Signed(-wing * .8f - flightYaw * .2f + command.CorticalArmLeft * .7f + command.ThrashArms * .8f + swimStroke);
            requested.RightArm = Signed(wing * .8f + flightYaw * .2f + command.CorticalArmRight * .7f + command.ThrashArms * .8f + swimStroke);
            var waterScale = swimming ? .25f : 1f;
            requested.LeftLeg = Signed(leftLeg + jump * .5f + takeoff * .25f - landing * .25f + command.CorticalLegLeft * .7f +
                command.Kick * .4f * waterScale + command.DodgeLeft * .5f * waterScale - command.DodgeRight * .5f * waterScale +
                command.ThrashLegs * .8f + swimStroke * .9f);
            requested.RightLeg = Signed(rightLeg + jump * .5f + takeoff * .25f - landing * .25f + command.CorticalLegRight * .7f +
                command.Kick * .4f * waterScale + command.DodgeRight * .5f * waterScale - command.DodgeLeft * .5f * waterScale +
                command.ThrashLegs * .8f + swimStroke * .9f);
            requested.Core = Signed(flightPower * .35f + jump * .25f + takeoff * .2f - landing * .2f + command.CorticalCore * .6f -
                command.Crouch * .5f + command.Stagger * .3f + (swimming ? swimStroke * .4f : 0f));
            requested.Head = Signed(yawFilter + flightYaw * .4f + command.CorticalHead * .6f);
            requested.PosturalTone = Unit(command.PosturalTone);
            requested.Righting = Signed(command.Righting);
            requested.CerebellarCorrection = Unit(command.CerebellarCorrection);
            requested.SupportLeft = Unit(command.SupportLeft);
            requested.SupportRight = Unit(command.SupportRight);
            requested.WithdrawalHead = Unit(command.WithdrawalHead);
            requested.WithdrawalCore = Unit(command.WithdrawalCore);
            requested.WithdrawalArmLeft = Unit(command.WithdrawalArmLeft);
            requested.WithdrawalArmRight = Unit(command.WithdrawalArmRight);
            requested.WithdrawalLegLeft = Unit(command.WithdrawalLegLeft);
            requested.WithdrawalLegRight = Unit(command.WithdrawalLegRight);
            requested.ThalamicRelay = Unit(command.ThalamicRelay);
            requested.CorticalDrive = Unit(command.CorticalDrive);
            requested.BasalGangliaInhibition = Unit(command.BasalGangliaInhibition);
            requested.CorticalArmLeft = Unit(command.CorticalArmLeft);
            requested.CorticalArmRight = Unit(command.CorticalArmRight);
            requested.CorticalLegLeft = Unit(command.CorticalLegLeft);
            requested.CorticalLegRight = Unit(command.CorticalLegRight);
            requested.CorticalCore = Unit(command.CorticalCore);
            requested.CorticalHead = Unit(command.CorticalHead);
            requested.Arousal = Unit(command.Arousal);
            requested.Collapse = Unit(command.Collapse);
            requested.Panic = Unit(command.Panic);
            requested.Survival = Unit(command.Survival);
            requested.Gasp = Unit(command.Gasp);
            requested.Stagger = Unit(command.Stagger);
            requested.ThrashArms = Unit(command.ThrashArms);
            requested.ThrashLegs = Unit(command.ThrashLegs);
            requested.SwimFlex = swimFlex;
            requested.SwimExtend = swimExtend;
            requested.SwimBalance = Signed(command.SwimBalance);
            requested.Crouch = Unit(command.Crouch);
            requested.Kick = Unit(command.Kick);
            requested.DodgeLeft = Unit(command.DodgeLeft);
            requested.DodgeRight = Unit(command.DodgeRight);
            requested.BackOff = Unit(command.BackOff);
            requested.Approach = Unit(command.Approach);
            requested.Shutdown = command.Shutdown;
            // A collapsed cortex owns the limp body: the pain cortex has
            // overwhelmed the arousal system, so the human motor channels
            // go silent. The fly channels keep running; the body simply no
            // longer holds itself up through them.
            if (Unit(command.Collapse) > .15f)
            {
                requested.Walk = 0f;
                requested.LeftArm = requested.RightArm = 0f;
                requested.LeftLeg = requested.RightLeg = 0f;
                requested.Core = requested.Head = 0f;
                requested.PosturalTone = 0f;
                requested.SupportLeft = requested.SupportRight = 0f;
                requested.WithdrawalHead = requested.WithdrawalCore = 0f;
                requested.WithdrawalArmLeft = requested.WithdrawalArmRight = 0f;
                requested.WithdrawalLegLeft = requested.WithdrawalLegRight = 0f;
                requested.SwimFlex = requested.SwimExtend = requested.SwimBalance = 0f;
            }
            lastCommand = RateLimit(lastCommand, requested, smoothingElapsed);
            return lastCommand;
        }

        public void Reset()
        {
            ResetMotion();
            lastCommand = default;
        }

        private static PersonMotorCommand BodyState(SensoryFrame frame, float freeze)
        {
            return new PersonMotorCommand
            {
                ReachGrab = 0f,
                LeftGrip = 0f,
                RightGrip = 0f,
                Freeze = freeze,
                Heal = Mathf.Clamp01(Unit(frame.Damage) + Unit(frame.Bleeding) + Unit(frame.LiquidHealing)),
                Stimulate = Unit(frame.LiquidStimulation),
                Calm = Unit(frame.LiquidSedation),
                Extinguish = Unit(frame.Fire)
            };
        }

        private void UpdateLocomotion(float backwardRequest, float elapsed)
        {
            locomotionDwell += elapsed;
            if (IsBackwardEntry(backwardRequest))
            {
                if (locomotionMode != -1)
                {
                    locomotionMode = -1;
                    locomotionDwell = 0f;
                }
            }
            else if (locomotionMode == 0 && forwardFilter >= ForwardEntryThreshold)
            {
                locomotionMode = 1;
                locomotionDwell = 0f;
            }
            else if (locomotionDwell >= .25f && ShouldStopLocomotion())
            {
                locomotionMode = 0;
                locomotionDwell = 0f;
            }
        }

        private bool ShouldStopLocomotion() => locomotionMode > 0 ? forwardFilter < LocomotionReleaseThreshold : backwardFilter < LocomotionReleaseThreshold;

        private float ResolveWalk(float escape)
        {
            if (escape > 0f) return escapeWalkDirection * escape * .7f;
            if (locomotionMode > 0) return forwardFilter;
            return locomotionMode < 0 ? -backwardFilter : 0f;
        }

        private static PersonMotorCommand RateLimit(PersonMotorCommand prior, PersonMotorCommand requested, float elapsed)
        {
            var maximumChange = MotorChangePerSecond * Mathf.Clamp(elapsed, 0f, .25f);
            requested.Walk = MoveTowards(prior.Walk, requested.Walk, maximumChange);
            requested.LeftArm = MoveTowards(prior.LeftArm, requested.LeftArm, maximumChange);
            requested.RightArm = MoveTowards(prior.RightArm, requested.RightArm, maximumChange);
            requested.LeftLeg = MoveTowards(prior.LeftLeg, requested.LeftLeg, maximumChange);
            requested.RightLeg = MoveTowards(prior.RightLeg, requested.RightLeg, maximumChange);
            requested.Core = MoveTowards(prior.Core, requested.Core, maximumChange);
            requested.Head = MoveTowards(prior.Head, requested.Head, maximumChange);
            requested.PosturalTone = MoveTowards(prior.PosturalTone, requested.PosturalTone, maximumChange);
            requested.Righting = MoveTowards(prior.Righting, requested.Righting, maximumChange);
            requested.CerebellarCorrection = MoveTowards(prior.CerebellarCorrection, requested.CerebellarCorrection, maximumChange);
            requested.SupportLeft = MoveTowards(prior.SupportLeft, requested.SupportLeft, maximumChange);
            requested.SupportRight = MoveTowards(prior.SupportRight, requested.SupportRight, maximumChange);
            requested.WithdrawalHead = MoveTowards(prior.WithdrawalHead, requested.WithdrawalHead, maximumChange);
            requested.WithdrawalCore = MoveTowards(prior.WithdrawalCore, requested.WithdrawalCore, maximumChange);
            requested.WithdrawalArmLeft = MoveTowards(prior.WithdrawalArmLeft, requested.WithdrawalArmLeft, maximumChange);
            requested.WithdrawalArmRight = MoveTowards(prior.WithdrawalArmRight, requested.WithdrawalArmRight, maximumChange);
            requested.WithdrawalLegLeft = MoveTowards(prior.WithdrawalLegLeft, requested.WithdrawalLegLeft, maximumChange);
            requested.WithdrawalLegRight = MoveTowards(prior.WithdrawalLegRight, requested.WithdrawalLegRight, maximumChange);
            requested.ThalamicRelay = MoveTowards(prior.ThalamicRelay, requested.ThalamicRelay, maximumChange);
            requested.CorticalDrive = MoveTowards(prior.CorticalDrive, requested.CorticalDrive, maximumChange);
            requested.BasalGangliaInhibition = MoveTowards(prior.BasalGangliaInhibition, requested.BasalGangliaInhibition, maximumChange);
            requested.CorticalArmLeft = MoveTowards(prior.CorticalArmLeft, requested.CorticalArmLeft, maximumChange);
            requested.CorticalArmRight = MoveTowards(prior.CorticalArmRight, requested.CorticalArmRight, maximumChange);
            requested.CorticalLegLeft = MoveTowards(prior.CorticalLegLeft, requested.CorticalLegLeft, maximumChange);
            requested.CorticalLegRight = MoveTowards(prior.CorticalLegRight, requested.CorticalLegRight, maximumChange);
            requested.CorticalCore = MoveTowards(prior.CorticalCore, requested.CorticalCore, maximumChange);
            requested.CorticalHead = MoveTowards(prior.CorticalHead, requested.CorticalHead, maximumChange);
            requested.Collapse = MoveTowards(prior.Collapse, requested.Collapse, maximumChange);
            requested.ThrashArms = MoveTowards(prior.ThrashArms, requested.ThrashArms, maximumChange);
            requested.ThrashLegs = MoveTowards(prior.ThrashLegs, requested.ThrashLegs, maximumChange);
            requested.SwimFlex = MoveTowards(prior.SwimFlex, requested.SwimFlex, maximumChange);
            requested.SwimExtend = MoveTowards(prior.SwimExtend, requested.SwimExtend, maximumChange);
            requested.SwimBalance = MoveTowards(prior.SwimBalance, requested.SwimBalance, maximumChange);
            requested.Crouch = MoveTowards(prior.Crouch, requested.Crouch, maximumChange);
            requested.Kick = MoveTowards(prior.Kick, requested.Kick, maximumChange);
            requested.DodgeLeft = MoveTowards(prior.DodgeLeft, requested.DodgeLeft, maximumChange);
            requested.DodgeRight = MoveTowards(prior.DodgeRight, requested.DodgeRight, maximumChange);
            requested.BackOff = MoveTowards(prior.BackOff, requested.BackOff, maximumChange);
            requested.Stagger = MoveTowards(prior.Stagger, requested.Stagger, maximumChange);
            requested.Panic = MoveTowards(prior.Panic, requested.Panic, maximumChange);
            return requested;
        }

        private void ResetMotion()
        {
            forwardFilter = backwardFilter = yawFilter = leftLegFilter = rightLegFilter = locomotionDwell = 0f;
            escapeWalkDirection = 0;
            locomotionMode = 0;
        }

        private static bool IsMovementPermitted(SensoryFrame frame, float freeze)
        {
            // A completely empty frame is only used by the mapper's narrow
            // Unity-free tests. The production adapter always supplies its
            // latest sample and separately refuses to actuate before one
            // exists. Once any lifecycle data is present, require a complete
            // living, non-brain-dead and conscious sample.
            if (!HasLifecycleSample(frame)) return true;
            return frame.HealthValid && frame.Alive && !frame.BrainDead && frame.ConsciousnessValid &&
                Unit(frame.Consciousness) > .8f && freeze < .5f;
        }

        private static bool IsBackwardEntry(float request) => request >= BackwardEntryThreshold;
        private static bool HasLifecycleSample(SensoryFrame frame) =>
            frame.HealthValid || frame.Alive || frame.BrainDead || frame.ConsciousnessValid;
        private static float TimerElapsedSeconds(float value) => IsFinite(value) && value > 0f ? value : DefaultStepSeconds;
        private static float SmoothingElapsedSeconds(float value) => Mathf.Clamp(TimerElapsedSeconds(value), 0f, .25f);
        private static float Ema(float prior, float target, float elapsed, float tau) =>
            prior + (target - prior) * (1f - (float)Math.Exp(-elapsed / tau));
        private static float MoveTowards(float prior, float target, float maximumChange)
        {
            var delta = target - prior;
            if (Math.Abs(delta) <= maximumChange)
            {
                return target;
            }

            return prior + Math.Sign(delta) * maximumChange;
        }

        private static float Unit(float value) => !IsFinite(value) ? 0f : Mathf.Clamp01(value);
        private static float Signed(float value) => !IsFinite(value) ? 0f : Mathf.Clamp(value, -1f, 1f);
        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
