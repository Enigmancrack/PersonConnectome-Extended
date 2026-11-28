using System;
using System.Collections.Generic;
using System.Text;

namespace Mod.Core
{
    /// <summary>Per-tick decomposition of the automatic teacher signal.</summary>
    internal readonly struct TeacherSignals
    {
        public readonly float Posture, Motion, Escape, Living, GetUp;
        public readonly float Harm, Vital, Fall, Down, Limb, Freeze, Spin, Total;
        public readonly float SwimUp, SwimSink, SwimStill, Guard, Overuse, Righting;
        public TeacherSignals(float posture, float motion, float escape, float living, float getUp,
            float harm, float vital, float fall, float down, float limb, float freeze, float spin,
            float swimUp = 0f, float swimSink = 0f, float swimStill = 0f,
            float guard = 0f, float overuse = 0f, float righting = 0f)
        {
            Posture = posture; Motion = motion; Escape = escape; Living = living; GetUp = getUp;
            Harm = harm; Vital = vital; Fall = fall; Down = down; Limb = limb; Freeze = freeze; Spin = spin;
            SwimUp = swimUp; SwimSink = swimSink; SwimStill = swimStill; Guard = guard; Overuse = overuse;
            Righting = righting;
            Total = posture + motion + escape + living + getUp - harm - vital - fall - down - limb - freeze - spin + swimUp - swimSink - swimStill + guard - overuse + righting;
        }
    }

    /// <summary>
    /// Three-factor plasticity: a Hebbian coincidence term gated by a phasic
    /// reward signal. Two independently bounded layers:
    ///  * decoder weights - a convex combination of readout populations per
    ///    motor channel, always normalized, so a request stays inside 0..1;
    ///  * synaptic weights - a bounded Hebbian change on edges that leave
    ///    annotated sensory populations, slowly relaxed to their baseline.
    ///
    /// The coincidence window is wider than a strict spike-timing rule because
    /// the runtime ticks at 20 Hz and a refractory period spans five ticks.
    /// This is an engineering approximation, not a biological learning model.
    /// </summary>
    internal sealed partial class LifBrain
    {
        // Decoder reference mix. Learning moves these weights but keeps their
        // normalized sum, so the initial behaviour matches the fixed decoder.
        private static readonly float[] ForwardReference = [.30f, .25f, .15f, .15f, .15f];
        private static readonly string[] ForwardPopulations = ["type:DNp09", "type:DNg100", "type:DNge053", "type:DNge050", "type:DNg97"];
        private static readonly float[] YawReference = [.5714f, .2857f, .1429f];
        private static readonly string[] YawPopulations = ["type:DNa02", "type:DNg13", "type:DNa01"];
        private const float YawWeightSum = 1.75f;

        private const float TraceDecay = .82f;
        private const float TraceFloor = .05f;
        // Ages 0..15 keep a trace at or above TraceFloor; age 16 is below it.
        private const int TraceWindowTicks = 16;
        private const float PhasicTauSeconds = 2.5f;
        private const float RewardAverageTauSeconds = 9f;
        private const float DecoderRate = .05f;
        private const float SynapticRate = .0025f;
        private const float SynapticMinFactor = .25f;
        private const float SynapticMaxFactor = 4f;
        private const float BaselineRelax = .002f;
        private const int BaselineRelaxPerTick = 128;
        private const int PlasticWritesPerTick = 800;
        // Hard ceiling on distinct learned synapses. Without it a long session
        // would keep adding dictionary entries until memory ran out.
        private const int MaxLearnedEdges = 200000;
        private const float FearTauSeconds = .6f;
        // Normal living behaviour: a slow average of real forward displacement.
        // The hump peaks at walking pace, so both freezing and hyperactivity pay
        // less; the first tick snaps the average so a constant pose is not a reward.
        private const float ActivityAverageTauSeconds = 4f;
        private const float LivingRate = .8f;
        private const float LivingSaturation = .8f;
        private const float AudioTraceTauSeconds = 1.2f;
        // A visual threat cue is not a single sample: the sight of a weapon or
        // an armed grenade persists while it stays in view. The short trace
        // bridges a glance and lets the following injury pair with it.
        private const float VisualTraceTauSeconds = 1.5f;
        // The visual cue extinguished slowly when it keeps appearing without
        // injury: watching a gun do nothing for minutes makes it ordinary again.
        private const float VisualExtinctionTauSeconds = 30f;
        private const float StartleSeconds = .6f;
        private const float ConditioningRate = .12f;

        private readonly float[] postTrace;
        private readonly int[] postTraceTick;
        private readonly IdSet postTraceIds;
        private readonly float[] forwardWeights = new float[ForwardReference.Length];
        private readonly float[] yawWeights = new float[YawReference.Length];
        // Open-addressing edge -> baseline map. A Dictionary lookup on every
        // plastic edge traversal was the dominant learning cost in the bench;
        // this keeps the same API with one array probe and no boxed hashing.
        private readonly EdgeBaselineTable edgeBaseline = new(MaxLearnedEdges * 2);
        private readonly List<int> edgeBaselineIds = new();
        private float dopamine, rewardAverage, manualReward;
        private float activityAverage;
        private bool activityInitialized;
        private float lastReward, lastShaping, lastHarm;
        private TeacherSignals lastTeacher;
        private float previousHealth = 1f, previousVitality = 1f, previousLimbLoss, previousBrainDamage, previousLungDamage, previousDisconnected;
        private bool previousDown, teacherPrimed;
        private float fearDrive, audioTrace, audioPrevious, startleRemaining, audioFearWeight = .15f;
        private float painPrevious;
        private float visualTrace, visualFearWeight = .25f;
        // Pain sensitization: repeated injury lowers the pain threshold
        // (gain 1..2.5, decay over ~5 minutes). It is a scalar adaptation
        // of the nociceptive drive, not a behavior branch and not a neuron.
        private float painSensitivity = 1f;
        private float currentFear, currentFlinch;
        private int relaxCursor, plasticWritesThisTick;
        private long learnedEdgeWrites;
        private bool learningEnabled = true;

        public bool LearningEnabled => learningEnabled;
        public float Dopamine => dopamine;
        public TeacherSignals LastTeacher => lastTeacher;
        public float FearLevel => currentFear;

        // Cheap gate for the controller's adaptive tick rate: only fear, a
        // startle or an actual motor request justify the full neural rate.
        public bool WantsFastTick =>
            spontaneousTicksRemaining > 0 ||
            currentFear > .05f || currentFlinch > .05f ||
            // A weak forward request is still a real walk request. It must keep
            // the brain at full rate even though the summed channel value is
            // far below the old .08 gate; otherwise the walk decays at 4 Hz.
            Math.Abs(lastCommand.FlyForward) > .02f ||
            Math.Abs(lastCommand.FlyBackward) > .05f ||
            Math.Abs(lastCommand.FlyHalt) + Math.Abs(lastCommand.FlyEscape) > .08f;
        public float FlinchLevel => currentFlinch;
        public int LearnedEdgeCount => edgeBaselineIds.Count;
        public long LearnedEdgeWrites => learnedEdgeWrites;
        public float AudioFearWeight => audioFearWeight;
        public float VisualFearWeight => visualFearWeight;
        public float PainSensitivity => painSensitivity;

        /// <summary>
        /// Descending fear/startle modulation. The learned scalar biases the
        /// brainstem halt and brake populations, so stopping under threat is
        /// produced by the connectome instead of by scaling the adapter walk
        /// request. A one-tick delay is intentional: the drive built this tick
        /// acts on the next neural integration.
        /// </summary>
        private void DriveDescendingModulation()
        {
            var fear = Unit(currentFear);
            if (fear > .001f)
            {
                Drive("type:DNg60", fear * .30f);
                Drive("type:DNg74_a", fear * .30f);
                Drive("type:DNg74_b", fear * .30f);
            }

            var startle = Unit(currentFlinch);
            if (startle > .001f)
            {
                Drive("type:AN19A018", startle * .50f);
            }
        }

        /// <summary>
        /// Serialize the small learned state (decoder weights + conditioning
        /// strengths + pain sensitivity) to a versioned, hash-guarded text
        /// blob. The per-edge synaptic traces are intentionally excluded: they
        /// relax to baseline over minutes and are too large to persist.
        /// </summary>
        public string ExportLearnedState()
        {
            var payload = new StringBuilder("PC_LEARNED v1");
            payload.Append("\nforward=");
            for (var i = 0; i < forwardWeights.Length; i++)
            {
                if (i > 0) payload.Append(',');
                payload.Append(forwardWeights[i].ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            }
            payload.Append("\nyaw=");
            for (var i = 0; i < yawWeights.Length; i++)
            {
                if (i > 0) payload.Append(',');
                payload.Append(yawWeights[i].ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            }
            payload.Append("\naudioFear=").Append(audioFearWeight.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            payload.Append("\nvisualFear=").Append(visualFearWeight.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            payload.Append("\npainSensitivity=").Append(painSensitivity.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            var body = payload.ToString();
            var hash = LearnedStateHash(body);
            return body + "\nhash=" + hash;
        }

        /// <summary>
        /// Restore learned state from ExportLearnedState output. Returns false
        /// and leaves the brain untouched on any mismatch or parse failure, so
        /// a corrupt profile falls back to the shipped prior instead of a bad
        /// weight.
        /// </summary>
        public bool ImportLearnedState(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            var hashIndex = text.LastIndexOf("\nhash=", StringComparison.Ordinal);
            if (hashIndex < 0) return false;
            var body = text.Substring(0, hashIndex);
            var hash = text.Substring(hashIndex + 6).Trim();
            if (!string.Equals(hash, LearnedStateHash(body), StringComparison.Ordinal)) return false;
            var lines = body.Split('\n');
            if (lines.Length < 1 || lines[0] != "PC_LEARNED v1") return false;

            float[]? forward = null, yaw = null;
            float audio = float.NaN, visual = float.NaN, sensitivity = float.NaN;
            foreach (var line in lines)
            {
                var sep = line.IndexOf('=');
                if (sep < 0) continue;
                var key = line.Substring(0, sep);
                var value = line.Substring(sep + 1);
                if (key == "forward") forward = ParseFloats(value);
                else if (key == "yaw") yaw = ParseFloats(value);
                else if (key == "audioFear") audio = ParseFloat(value);
                else if (key == "visualFear") visual = ParseFloat(value);
                else if (key == "painSensitivity") sensitivity = ParseFloat(value);
            }

            if (forward == null || forward.Length != forwardWeights.Length) return false;
            if (yaw == null || yaw.Length != yawWeights.Length) return false;
            if (!IsFinite(audio) || !IsFinite(visual) || !IsFinite(sensitivity)) return false;
            for (var i = 0; i < forwardWeights.Length; i++) if (!IsFinite(forward[i])) return false;
            for (var i = 0; i < yawWeights.Length; i++) if (!IsFinite(yaw[i])) return false;

            // Apply only after full validation.
            Array.Copy(forward, forwardWeights, forwardWeights.Length);
            Array.Copy(yaw, yawWeights, yawWeights.Length);
            audioFearWeight = Clamp(audio, 0f, 1f);
            visualFearWeight = Clamp(visual, 0f, 1f);
            painSensitivity = Clamp(sensitivity, 1f, 2.5f);
            return true;
        }

        private static float[] ParseFloats(string value)
        {
            var parts = value.Split(',');
            var result = new float[parts.Length];
            for (var i = 0; i < parts.Length; i++)
            {
                if (!float.TryParse(parts[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out result[i]))
                    return [];
            }
            return result;
        }

        private static float ParseFloat(string value) =>
            float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var result) ? result : float.NaN;

        private static string LearnedStateHash(string body)
        {
            // Non-cryptographic, deterministic fingerprint. The file is local
            // player state, not a trust boundary; this only guards corruption.
            uint hash = 2166136261u;
            foreach (var c in body)
            {
                hash ^= (byte)c;
                hash *= 16777619u;
            }
            return hash.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
        }

        // The shipped starting point comes from the offline micro-training run
        // (tools/Pretrain). ResetLearning returns to this same baseline.
        // Lazy trace decay: the table turns an age in ticks into the same
        // factor the old per-tick sweep applied. Reading is O(1) and the sweep
        // only removes stale ids, so walk activity no longer pays for a full
        // decay pass over every recently fired neuron on every tick.
        private static readonly float[] TraceDecayTable = BuildTraceDecayTable();

        private static float[] BuildTraceDecayTable()
        {
            var table = new float[TraceWindowTicks];
            var value = 1f;
            for (var i = 0; i < table.Length; i++)
            {
                table[i] = value;
                value *= TraceDecay;
            }

            return table;
        }

        private static float[] InitialForward => LearnedPolicy.ForwardFitted ? LearnedPolicy.Forward : ForwardReference;
        private static float[] InitialYaw => LearnedPolicy.Yaw;

        private void InitializeLearning()
        {
            Array.Copy(InitialForward, forwardWeights, Math.Min(InitialForward.Length, forwardWeights.Length));
            Array.Copy(InitialYaw, yawWeights, Math.Min(InitialYaw.Length, yawWeights.Length));
            audioFearWeight = Clamp(LearnedPolicy.InitialAudioFear, 0f, 1f);
            visualFearWeight = Clamp(LearnedPolicy.InitialVisualFear, 0f, 1f);
            painSensitivity = 1f;
        }

        public void SetLearningEnabled(bool enabled)
        {
            learningEnabled = enabled;
        }

        public void AddManualReward(float value)
        {
            if (!IsFinite(value)) return;
            manualReward = Clamp(manualReward + value, -2f, 2f);
        }

        public void ResetLearning()
        {
            foreach (var edge in edgeBaselineIds)
            {
                if (edgeBaseline.TryGetValue(edge, out var baseline)) asset.SetWeight(edge, baseline);
            }

            edgeBaseline.Clear();
            edgeBaselineIds.Clear();
            Array.Copy(InitialForward, forwardWeights, Math.Min(InitialForward.Length, forwardWeights.Length));
            Array.Copy(InitialYaw, yawWeights, Math.Min(InitialYaw.Length, yawWeights.Length));
            dopamine = rewardAverage = lastReward = lastShaping = lastHarm = 0f;
            activityAverage = 0f;
            activityInitialized = false;
            lastTeacher = default;
            previousHealth = previousVitality = 1f;
            previousLimbLoss = previousBrainDamage = previousLungDamage = previousDisconnected = 0f;
            previousDown = false;
            teacherPrimed = false;
            fearDrive = audioTrace = audioPrevious = startleRemaining = 0f;
            painPrevious = 0f;
            visualTrace = 0f;
            currentFear = currentFlinch = 0f;
            audioFearWeight = Clamp(LearnedPolicy.InitialAudioFear, 0f, 1f);
            visualFearWeight = Clamp(LearnedPolicy.InitialVisualFear, 0f, 1f);
            painSensitivity = 1f;
            learnedEdgeWrites = 0;
            relaxCursor = 0;
            ClearTraces();
        }

        public string LearningSummary
        {
            get
            {
                var forward = "";
                for (var i = 0; i < forwardWeights.Length; i++)
                {
                    if (i > 0) forward += " ";
                    forward += Format(forwardWeights[i]);
                }

                return "LEARNING " + (learningEnabled ? "ON" : "OFF") + "  dopamine=" + Format(dopamine) +
                    "  reward=" + Format(lastReward) + " (shaping=" + Format(lastShaping) + " harm=" + Format(lastHarm) + ")" +
                    "\n  decoder weights forward=" + forward +
                    "\n  yaw weights=" + Format(yawWeights[0]) + " " + Format(yawWeights[1]) + " " + Format(yawWeights[2]) +
                    "\n  changed synapses=" + edgeBaselineIds.Count + "  lifetime writes=" + learnedEdgeWrites +
                    "\n  fear=" + Format(currentFear) + "  flinch=" + Format(currentFlinch) + "  audio-fear=" + Format(audioFearWeight) + "  visual-fear=" + Format(visualFearWeight) + "  pain-sensitivity=" + Format(painSensitivity) +
                    "\n  teacher escape=" + Format(lastTeacher.Escape) + " get-up=" + Format(lastTeacher.GetUp) +
                    " living=" + Format(lastTeacher.Living) +
                    " fall=" + Format(lastTeacher.Fall) + " vital=" + Format(lastTeacher.Vital) + " limb=" + Format(lastTeacher.Limb) +
                    " freeze=" + Format(lastTeacher.Freeze) + " spin=" + Format(lastTeacher.Spin) +
                    " swim-up=" + Format(lastTeacher.SwimUp) + " swim-sink=" + Format(lastTeacher.SwimSink) + " swim-still=" + Format(lastTeacher.SwimStill) + " righting=" + Format(lastTeacher.Righting) +
                    " guard=" + Format(lastTeacher.Guard) + " overuse=" + Format(lastTeacher.Overuse) +
                    "\nLearning runs automatically from posture, motion, events and harm. " +
                    "It is a reward-gated Hebbian approximation, not a biological model.";
            }
        }

        private void AdvanceLearning(SensoryFrame sensory, float elapsedSeconds)
        {
            var dt = SmoothingElapsedSeconds(elapsedSeconds);
            if (dt <= 0f) dt = .05f;
            plasticWritesThisTick = 0;

            var alive = sensory.Alive && !sensory.BrainDead && Unit(sensory.Unconscious) < .5f;
            var upright = sensory.TiltValid ? 1f - Math.Min(1f, Math.Abs(Signed(sensory.SignedTilt))) : .5f;
            var speed = sensory.VelocityValid ? Math.Abs(sensory.Velocity) : 0f;
            // Forward projection: when the head facing is known, only motion
            // along that facing counts as walking. Backing up is not normal
            // locomotion and must not farm the motion term.
            var forwardSpeed = speed;
            if (sensory.VelocityValid && sensory.GazeValid && IsFinite(sensory.GazeHeadingDegrees))
            {
                var heading = sensory.GazeHeadingDegrees * (float)(Math.PI / 180.0);
                forwardSpeed = Math.Max(0f, sensory.VelocityX * (float)Math.Cos(heading) +
                    sensory.VelocityY * (float)Math.Sin(heading));
            }
            // Below the displacement threshold a twitch is not locomotion, so
            // it must not pay. This blocks the "vibrate in place" solution.
            var motion = sensory.VelocityValid && forwardSpeed >= .06f ? Math.Min(1f, forwardSpeed * .35f) : 0f;
            var posture = alive ? .45f * upright : 0f;
            var motionReward = alive ? .5f * motion : 0f;

            var firstTeacherTick = !teacherPrimed;
            // Event-based automatic teacher. Transitions are what carry the
            // lesson (a fall, a get-up, a lost limb, a vital hit), while the
            // posture and motion terms keep a dense gradient between events.
            var health = sensory.HealthValid ? Unit(sensory.Health) : 1f;
            var vitality = sensory.VitalityValid ? Unit(sensory.Vitality) : health;
            var limbLoss = Unit(sensory.LimbLoss);
            var disconnected = Unit(sensory.Disconnected);
            var brainDamage = Unit(sensory.BrainDamage);
            var lungDamage = Unit(sensory.LungDamage);
            var down = !alive || Unit(sensory.Fall) > .5f ||
                (sensory.TiltValid && Math.Abs(Signed(sensory.SignedTilt)) > .55f);
            var fall = teacherPrimed && down && !previousDown ? .9f : 0f;
            var getUp = teacherPrimed && !down && previousDown && alive ? .7f : 0f;
            var vital = teacherPrimed
                ? 2.5f * Math.Max(0f, previousVitality - vitality) +
                  1.5f * Math.Max(0f, previousHealth - health) *
                  (.35f + .65f * Math.Min(1f, Unit(sensory.TouchHead) + Unit(sensory.TouchCore))) +
                  1.5f * Math.Max(0f, brainDamage - previousBrainDamage) +
                  1.5f * Math.Max(0f, lungDamage - previousLungDamage)
                : 0f;
            var limb = teacherPrimed
                ? 2f * (Math.Max(0f, limbLoss - previousLimbLoss) + .5f * Math.Max(0f, disconnected - previousDisconnected))
                : 0f;
            var teacherThreat = Math.Max(Unit(sensory.DamageEvent),
                Math.Max(Unit(sensory.Projectile), Math.Max(Unit(sensory.Fire), Math.Max(Unit(sensory.Pain),
                Math.Max(Unit(sensory.VisualApproach), Unit(sensory.Lava))))));
            // Direction-aware escape: motion away from the threat pays full
            // escape reward, motion toward it pays only a quarter. Vision is
            // preferred over sound because a projectile is usually seen first;
            // direction is world-horizontal and matches VelocityX.
            var threatDirectionValid = false;
            var threatDirection = 0f;
            if (sensory.VisionDirectionValid && Math.Abs(sensory.VisionDirection) > .001f)
            {
                threatDirection = sensory.VisionDirection;
                threatDirectionValid = true;
            }
            else if (sensory.SoundDirectionValid && Math.Abs(sensory.SoundDirection) > .001f)
            {
                threatDirection = sensory.SoundDirection;
                threatDirectionValid = true;
            }
            var horizontalSpeed = sensory.VelocityValid ? Math.Abs(sensory.VelocityX) : 0f;
            var away = threatDirectionValid && horizontalSpeed > .02f
                ? Math.Max(0f, Math.Sign(-threatDirection) * sensory.VelocityX / horizontalSpeed)
                : (threatDirectionValid ? 0f : 1f);
            var directionFactor = .25f + .75f * away;
            // Fleeing under threat is reinforced; freezing while a threat is
            // present is mildly penalised. Quiet, upright stillness is rewarded
            // so the baseline does not drift into constant motion.
            var escape = alive && !down && teacherThreat > .1f && motion > .1f
                ? .35f * motion * Math.Min(1f, teacherThreat + .5f) * directionFactor : 0f;
            var freeze = alive && !down && teacherThreat > .2f && motion < .05f ? .12f : 0f;
            // Guarding: when hurt, staying still protects the injured limb;
            // moving fast while hurt is penalised. This is a teacher reward,
            // not a behavior gate — the brain learns the guarding policy.
            var hurt = Unit(sensory.Pain) + Unit(sensory.DamageEvent);
            var guard = alive && !down && hurt > .3f && motion < .1f ? .15f * hurt : 0f;
            var overuse = alive && !down && hurt > .3f && motion > .3f ? .10f * hurt : 0f;
            // Righting reaction: vestibular and proprioceptive reflexes reward
            // angular motion that opposes an existing tilt, not only the
            // absence of a fall. An upright body earns nothing here; a frozen
            // tilted body cannot farm it because the term needs real motion.
            var tilt = sensory.TiltValid ? Signed(sensory.SignedTilt) : 0f;
            var righting = alive && !down && sensory.TiltValid && Math.Abs(tilt) > .15f && sensory.AngularVelocityValid
                ? .2f * Math.Min(1f, Math.Max(0f, -Math.Sign(tilt) * sensory.AngularVelocity) / 120f)
                : 0f;
            // Rotating on the spot is not escape. Jitter without displacement
            // is penalised so a learned policy cannot farm the motion term.
            var spinning = alive && !down && sensory.AngularVelocityValid && speed < .08f
                ? Math.Min(1f, Math.Abs(sensory.AngularVelocity) / 180f) : 0f;
            var spin = .10f * spinning;
            if (!activityInitialized)
            {
                activityAverage = motion;
                activityInitialized = true;
            }
            activityAverage = Ema(activityAverage, motion, dt, ActivityAverageTauSeconds);
            var activity = Math.Min(1f, Math.Max(0f, activityAverage));
            // The hump pays most at a walking pace and less at both ends. A
            // frozen body therefore has nothing to reinforce, while a body that
            // only twitches or spins never reaches the peak.
            var living = alive && !down ? LivingRate * activity * (1f - Math.Min(1f, activity / LivingSaturation)) : 0f;
            var downPenalty = alive && down ? .10f : 0f;
            // A projectile in flight is a predictor, not damage yet: it drives
            // the escape term but is not charged as harm. Actual hits are
            // charged through DamageEvent, which is what teaches "flee before
            // impact" instead of "any threat makes every action negative".
            var harm = 1.6f * Unit(sensory.DamageEvent) + .7f * Unit(sensory.Pain) + .8f * Unit(sensory.Fire) +
                .5f * Unit(sensory.Shock) + (alive ? 0f : .5f);
            // Dense survival terms set the baseline; event terms are what the
            // phasic dopamine actually reports. Without this split the slow
            // baseline of standing still keeps dopamine positive for the first
            // half-minute and every active population gets reinforced, which is
            // credit assigned to nothing.
            var survival = posture + motionReward + living;
            // Underwater survival: reward ascent, penalise sinking, and mildly
            // penalise thrashing stillness in deep water. The teacher does not
            // write the graph; the decoder learns which populations answer.
            var underwater = alive && !down && sensory.UnderWater > .5f;
            var verticalSpeed = sensory.VelocityValid && sensory.VelocityZValid ? sensory.VelocityZ : 0f;
            var swimUp = underwater && verticalSpeed > .08f ? .6f * Math.Min(1f, verticalSpeed * 4f) : 0f;
            var swimSink = underwater && verticalSpeed < -.08f ? .5f * Math.Min(1f, -verticalSpeed * 4f) : 0f;
            var swimStill = underwater && Math.Abs(verticalSpeed) < .03f && motion < .05f && sensory.Oxygen < .5f ? .15f : 0f;
            var events = Clamp(escape + getUp - harm - vital - fall - downPenalty - limb - freeze - spin + swimUp - swimSink - swimStill + guard - overuse + righting, -1.5f, 1f);
            var reward = survival + events + manualReward;
            manualReward *= 1f - Math.Min(1f, dt * 2f);

            lastTeacher = new TeacherSignals(posture, motionReward, escape, living, getUp,
                harm, vital, fall, downPenalty, limb, freeze, spin, swimUp, swimSink, swimStill, guard, overuse, righting);
            previousHealth = health;
            previousVitality = vitality;
            previousLimbLoss = limbLoss;
            previousBrainDamage = brainDamage;
            previousLungDamage = lungDamage;
            previousDisconnected = disconnected;
            previousDown = down;
            teacherPrimed = true;

            // Snap the baseline on the first tick: with no history the current
            // state is the expectation, so merely existing is not a reward.
            if (firstTeacherTick) rewardAverage = survival;
            rewardAverage = Ema(rewardAverage, survival, dt, RewardAverageTauSeconds);
            var phasicSample = Clamp((survival - rewardAverage) + (events + manualReward) * 2f, -1f, 1f);
            dopamine = Ema(dopamine, phasicSample, dt, PhasicTauSeconds);
            lastReward = reward;
            lastShaping = survival;
            lastHarm = harm + vital + fall + downPenalty + limb + freeze + spin;

            var threat = Math.Max(Unit(sensory.DamageEvent),
                Math.Max(Unit(sensory.Projectile), Math.Max(Unit(sensory.Fire), Math.Min(1f, Unit(sensory.Pain) * painSensitivity))));
            fearDrive = Ema(fearDrive, threat, dt, FearTauSeconds);
            // Pain sensitization: repeated injury lowers the pain threshold
            // (gain 1..2.5, decay over ~5 minutes). Scalar adaptation, not
            // a behavior branch and not a neuron.
            if (threat > .05f)
                painSensitivity = Math.Min(2.5f, painSensitivity + .05f * threat);
            painSensitivity = 1f + (painSensitivity - 1f) * (float)Math.Exp(-dt / 300f);
            if (painSensitivity < 1f) painSensitivity = 1f;
            // A sound is a transient event, not a body-like quantity: instant
            // attack, slow release. The release is what keeps a gunshot
            // "present" long enough to be paired with the damage that follows.
            var released = audioTrace * (1f - Math.Min(1f, dt / AudioTraceTauSeconds));
            audioTrace = Math.Max(audioDrive, released);
            // The sight of a weapon or an armed explosive is the visual CS. It
            // is a generic encoder value, not an object label: any small
            // compact object that reliably precedes injury gains threat value.
            var visualCue = Math.Max(weaponCueDrive, explosiveCueDrive);
            var visualReleased = visualTrace * (1f - Math.Min(1f, dt / VisualTraceTauSeconds));
            visualTrace = Math.Max(visualCue, visualReleased);
            if (threat > .05f && audioTrace > .15f)
            {
                // Classical conditioning: a sound that keeps preceding harm
                // becomes frightening on its own.
                audioFearWeight = Math.Min(1f, audioFearWeight + ConditioningRate * threat * audioTrace);
            }
            if (threat > .05f && visualTrace > .15f)
            {
                // The same rule for the visual cue. The prior is deliberately
                // sub-threshold, so a first sighting alerts but does not script
                // flight; repeated pairings with injury raise the learned fear.
                visualFearWeight = Math.Min(1f, visualFearWeight + ConditioningRate * threat * visualTrace);
            }
            else if (visualTrace > .15f && threat <= .05f)
            {
                // Extinction: the cue without the outcome drifts back toward
                // the shipped prior, so a harmless gun does not stay terrifying.
                var visualBaseline = Clamp(LearnedPolicy.InitialVisualFear, 0f, 1f);
                visualFearWeight += (visualBaseline - visualFearWeight) * Math.Min(1f, dt / VisualExtinctionTauSeconds);
            }

            var rise = audioDrive - audioPrevious;
            audioPrevious = audioDrive;
            if (rise > .35f && audioDrive > .45f) startleRemaining = StartleSeconds;
            // Fast nociceptive reflex: a sharp pain/damage spike triggers the
            // same startle channel as a loud sound, at 1-3 ticks (50-150 ms).
            var painNow = Unit(sensory.Pain) + Unit(sensory.DamageEvent);
            var painRise = painNow - painPrevious;
            painPrevious = painNow;
            if (painRise > .35f && painNow > .45f) startleRemaining = StartleSeconds;
            startleRemaining = Math.Max(0f, startleRemaining - dt);
            currentFear = Math.Min(1f, fearDrive + audioFearWeight * audioTrace + visualFearWeight * visualTrace);
            currentFlinch = startleRemaining > 0f ? 1f : Math.Min(1f, fearDrive * .6f + audioFearWeight * audioTrace * .8f + visualFearWeight * visualTrace * .4f);

            // Traces must keep decaying while learning is paused, otherwise a
            // pause would leave stale post-synaptic marks that fire all at once
            // when learning resumes.
            DecayTraces();
            if (!learningEnabled) return;

            UpdateDecoderWeights(dt);
            RelaxWeights();
        }

        private void UpdateDecoderWeights(float dt)
        {
            if (Math.Abs(dopamine) < .02f) return;
            var scale = DecoderRate * dopamine * Math.Min(1f, dt * 20f);
            var changed = false;
            for (var i = 0; i < ForwardPopulations.Length; i++)
            {
                var activity = MotorActivity(ForwardPopulations[i]);
                if (activity <= 0f) continue;
                forwardWeights[i] = Math.Max(0f, forwardWeights[i] + scale * activity);
                changed = true;
            }

            if (changed) NormalizeWeights(forwardWeights, 1f);

            var yawChanged = false;
            for (var i = 0; i < YawPopulations.Length; i++)
            {
                var activity = Math.Abs(MotorActivity(YawPopulations[i], "R") - MotorActivity(YawPopulations[i], "L"));
                if (activity <= 0f) continue;
                yawWeights[i] = Math.Max(0f, yawWeights[i] + scale * activity);
                yawChanged = true;
            }

            if (yawChanged) NormalizeWeights(yawWeights, YawWeightSum);
        }

        private static void NormalizeWeights(float[] weights, float target)
        {
            var sum = 0f;
            for (var i = 0; i < weights.Length; i++) sum += weights[i];
            if (sum <= .0001f)
            {
                var equal = target / weights.Length;
                for (var i = 0; i < weights.Length; i++) weights[i] = equal;
                return;
            }

            var scale = target / sum;
            for (var i = 0; i < weights.Length; i++) weights[i] *= scale;
        }

        private void DecayTraces()
        {
            // Values are evaluated lazily by TraceValue. The sweep only has to
            // drop ids whose age has left the window; doing it every eighth
            // tick is invisible to the learning window because a too-old trace
            // reads as zero anyway.
            if ((simulationTick & 7) != 0) return;
            for (var i = postTraceIds.Count - 1; i >= 0; i--)
            {
                var id = postTraceIds[i];
                var age = (int)simulationTick - postTraceTick[id];
                if (age >= 0 && age < TraceWindowTicks) continue;
                postTrace[id] = 0f;
                postTraceIds.RevokeIfMember(id);
                postTraceIds.RemoveBackward(i);
            }
        }

        private float TraceValue(int neuronId)
        {
            var age = (int)simulationTick - postTraceTick[neuronId];
            return age >= 0 && age < TraceDecayTable.Length ? postTrace[neuronId] * TraceDecayTable[age] : 0f;
        }

        private void ClearTraces()
        {
            for (var i = 0; i < postTraceIds.Count; i++) postTrace[postTraceIds[i]] = 0f;
            postTraceIds.Clear();
        }

        private void MarkPostTrace(int neuronId)
        {
            if (!learningEnabled) return;
            postTrace[neuronId] = 1f;
            postTraceTick[neuronId] = (int)simulationTick;
            postTraceIds.TryAdd(neuronId);
        }

        private void LearnSynapse(int edgeIndex, int target)
        {
            if (!learningEnabled || plasticWritesThisTick >= PlasticWritesPerTick) return;
            var drive = dopamine;
            if (drive > -.02f && drive < .02f) return;
            var trace = TraceValue(target);
            if (trace < TraceFloor) return;
            var current = asset.WeightAt(edgeIndex);
            if (!edgeBaseline.TryGetValue(edgeIndex, out var baseline))
            {
                if (edgeBaseline.Count >= MaxLearnedEdges) return;
                baseline = current;
                edgeBaseline.TryAdd(edgeIndex, baseline);
                edgeBaselineIds.Add(edgeIndex);
            }

            var next = Clamp(current + SynapticRate * drive * trace,
                baseline * SynapticMinFactor, baseline * SynapticMaxFactor);
            if (next == current) return;
            asset.SetWeight(edgeIndex, next);
            learnedEdgeWrites++;
            plasticWritesThisTick++;
        }

        private void RelaxWeights()
        {
            if (edgeBaselineIds.Count == 0) return;
            var limit = Math.Min(BaselineRelaxPerTick, edgeBaselineIds.Count);
            for (var i = 0; i < limit; i++)
            {
                if (relaxCursor >= edgeBaselineIds.Count) relaxCursor = 0;
                var edge = edgeBaselineIds[relaxCursor++];
                if (!edgeBaseline.TryGetValue(edge, out var baseline)) continue;
                var current = asset.WeightAt(edge);
                var next = current + (baseline - current) * BaselineRelax;
                if (Math.Abs(next - current) < .00001f) continue;
                asset.SetWeight(edge, next);
            }
        }

        private float WeightedMotorActivity(string[] populations, float[] weights)
        {
            var total = 0f;
            for (var i = 0; i < populations.Length; i++)
            {
                var weight = weights[i];
                if (weight <= .0001f) continue;
                total += MotorActivity(populations[i]) * weight;
            }

            return total;
        }

        private float WeightedYawActivity()
        {
            var total = 0f;
            for (var i = 0; i < YawPopulations.Length; i++)
            {
                var weight = yawWeights[i];
                if (weight <= .0001f) continue;
                total += (MotorActivity(YawPopulations[i], "R") - MotorActivity(YawPopulations[i], "L")) * weight;
            }

            return total;
        }

        private sealed class EdgeBaselineTable
        {
            private readonly int[] keys;
            private readonly float[] values;
            private readonly int mask;
            private int count;

            public EdgeBaselineTable(int minimumCapacity)
            {
                var size = 1;
                while (size < minimumCapacity) size <<= 1;
                keys = new int[size];
                for (var i = 0; i < keys.Length; i++) keys[i] = -1;
                values = new float[size];
                mask = size - 1;
            }

            public int Count => count;

            public bool TryGetValue(int edge, out float value)
            {
                var index = (int)((uint)edge * 2654435761u) & mask;
                while (true)
                {
                    var key = keys[index];
                    if (key == edge)
                    {
                        value = values[index];
                        return true;
                    }

                    if (key < 0)
                    {
                        value = 0f;
                        return false;
                    }

                    index = (index + 1) & mask;
                }
            }

            public bool TryAdd(int edge, float value)
            {
                var index = (int)((uint)edge * 2654435761u) & mask;
                while (true)
                {
                    var key = keys[index];
                    if (key == edge) return false;
                    if (key < 0)
                    {
                        keys[index] = edge;
                        values[index] = value;
                        count++;
                        return true;
                    }

                    index = (index + 1) & mask;
                }
            }

            public void Clear()
            {
                for (var i = 0; i < keys.Length; i++) keys[i] = -1;
                count = 0;
            }
        }

        // ---- Offline trainer surface -------------------------------------
        // tools/Pretrain compiles these sources directly and needs to read the
        // same per-tick population activity the decoder consumes, plus the
        // reference decoder it starts from. Nothing here is used in game.

        internal int NeuronCountForTraining => asset.NeuronCount;
        internal void PulsePopulationForTraining(string name, float value, float direction = 0f) => Drive(name, value, direction);
        internal int SpontaneousRemainingForTraining => spontaneousTicksRemaining;
        internal int SpontaneousPopulationForTraining => spontaneousPopulation;
        internal int SpontaneousBoutsForTraining => spontaneousBouts;
        internal int PopulationCountForTraining(string name) => asset.Population(name).Count;
        internal void SetSpontaneousForTraining(bool enabled) => spontaneousEnabled = enabled;

        internal static string[] DecoderForwardPopulations => ForwardPopulations;
        internal static string[] DecoderYawPopulations => YawPopulations;
        internal static float[] DecoderForwardReference => ForwardReference;
        internal static float[] DecoderYawReference => YawReference;
        internal static float DecoderYawWeightSum => YawWeightSum;

        // Synaptic training surface for tools/Train. Edge indices below
        // BaseEdgeCount belong to the untouched legacy subgraph and must
        // never be baked back into the payload.
        internal int TrainingEdgeStart => ConnectomeAssetIdentity.BaseEdgeCount;
        internal int TrainingEdgeCount => asset.EdgeCount;
        internal float TrainingWeight(int edgeIndex) => asset.WeightAt(edgeIndex);
        internal void TrainingSetWeight(int edgeIndex, float value) => asset.SetWeight(edgeIndex, value);

        internal float ProbeActivity(string population, string? side = null) => MotorActivity(population, side);

        internal void ReadDecoderWeights(float[] forward, float[] yaw)
        {
            Array.Copy(forwardWeights, forward, Math.Min(forwardWeights.Length, forward.Length));
            Array.Copy(yawWeights, yaw, Math.Min(yawWeights.Length, yaw.Length));
        }

        internal void WriteDecoderWeights(float[] forward, float[] yaw)
        {
            if (forward.Length == forwardWeights.Length)
            {
                Array.Copy(forward, forwardWeights, forwardWeights.Length);
                NormalizeWeights(forwardWeights, 1f);
            }

            if (yaw.Length == yawWeights.Length)
            {
                Array.Copy(yaw, yawWeights, yawWeights.Length);
                NormalizeWeights(yawWeights, YawWeightSum);
            }
        }
    }
}
