using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Events;
using Mod.Core;

namespace Mod.Adapters
{
    /// <summary>
    /// People Playground implementation of the shared body adapter contract.
    /// All reflection, Unity physics, liquids, and status effects stay in this layer.
    /// </summary>
    internal sealed class PeoplePlaygroundPersonAdapter : IBodyAdapter
    {
        private const float DeathHealthThreshold = .001f;
        private const float ContactImpactAlertThreshold = .15f;
        private const float NativeWalkingGate = .5f;
        private const float ChemistryChangePerSecond = 1f;
        // A body is roughly two scene units tall, so a head one body length
        // below the surface reads as fully submerged.
        private const float WaterDepthNormalizer = 2f;
        // Water drag is applied per collider grid point, so a neural command
        // needs full influence and a joint target faster than the land default
        // to produce visible limb motion in water.
        private const float WaterMotorInfluenceScale = 4f;
        private const float WaterJointSpeedDegreesPerSecond = 90f;
        private const string Unknown = "unknown";
        private static readonly string[] HeadNames = ["head", "neck", "brain", "skull"];
        private static readonly string[] ArmNames = ["hand", "finger", "thumb", "palm", "wrist", "arm", "elbow"];
        private static readonly string[] LegNames = ["foot", "toe", "ankle", "leg", "knee", "thigh"];
        private static readonly string[] CoreNames = ["body", "chest", "torso", "pelvis", "hip", "stomach", "waist"];
        private readonly GameObject root;
        private readonly PersonBehaviour person;
        private readonly SpawnableAsset? pumpkinAsset;
        private readonly List<LimbBehaviour> limbs = [];
        private readonly HashSet<LimbBehaviour> limbMembership = [];
        private readonly List<PersonConnectomeLimbController> limbControllers = [];
        private readonly List<LimbBehaviour> discoveredLimbs = [];
        private readonly Dictionary<CirculationBehaviour, float> bloodBaselines = [];
        private readonly Dictionary<LimbBehaviour, LimbHealthSample> healthSamples = [];
        private readonly Action<float> reportCollision;
        private readonly Action<float>? reportProjectile;
        private float appliedWalk;
        // When false the brain only steers the native walk request, chemistry
        // and reactions; the game keeps its own pose, balance and upright
        // assist, which is what lets a stock-looking human simply stand.
        public bool NeuralLimbControl { get; set; } = true;
        private int appliedLimbCount;
        private float jointSpeedLimit = 30f;
        private bool jointSpeedValid = true;
        private bool hasAppliedControl;
        private float visionRadius;
        private readonly Collider2D[] nearbyColliders = new Collider2D[128];
        private readonly NearbyScanState nearbyScanState = new();
        private readonly HashSet<PhysicalBehaviour> lightOwners = [];
        private readonly HashSet<SpriteRenderer> sampledLightSprites = [];
        private readonly List<LightSprite> nativeLightSprites = [];
        private readonly List<SpriteRenderer> lightSpriteBuffer = [];
        private readonly List<SpriteRenderer> groupSpriteBuffer = [];
        private readonly List<FlashlightAttachmentBehaviour> flashlightAttachments = [];
        private readonly Dictionary<PhysicalBehaviour, ComponentDiscovery> componentCache = [];
        private readonly List<PhysicalBehaviour> componentCacheOwners = [];
        private readonly Queue<PhysicalBehaviour> discoveryRefreshQueue = [];
        private readonly HashSet<PhysicalBehaviour> queuedDiscoveryOwners = [];
        private readonly HashSet<PhysicalBehaviour> sampledOwners = [];
        private readonly List<Component> componentBuffer = [];
        private int componentCacheSweepIndex;
        private int componentDiscoveryExpiryCursor;
        private int currentDiscoveryRefreshBudget;
        private int limbDiscoverySamples;
        private int lastRootChildCount = -1;
        private const int MaxLightSpritesPerSample = 64;
        // Keep discovery work bounded even when many nearby objects expire together.
        private const int MaxComponentDiscoveryRefreshesPerSample = 4;
        private const int MaxComponentDiscoveryRemovalsPerSample = 4;
        private const int MaxComponentDiscoveryExpiryChecksPerSample = 16;
        private const float ComponentDiscoveryMaxAgeSeconds = 3f;
        private const float ComponentDiscoveryEvictionAgeSeconds = 10f;
        private const int LimbDiscoveryRefreshSamples = 20;
        private readonly RaycastHit2D[] visionLinecastHits = new RaycastHit2D[32];
        private readonly RaycastHit2D[] blastLinecastHits = new RaycastHit2D[8];
        private const int MaxVisualCandidates = 16;
        private readonly Collider2D[] visualCandidates = new Collider2D[MaxVisualCandidates];
        private readonly Vector2[] visualPoints = new Vector2[MaxVisualCandidates];
        private readonly float[] visualDistances = new float[MaxVisualCandidates];
        private float collision;
        private float vibration;
        private float projectile;
        private float walkingIntent;
        private bool walkingIntentActive;
        private readonly PeoplePlaygroundPersonMotorMapper motorMapper = new();
        private PersonMotorCommand lastMotorCommand;
        private SensoryFrame lastFrame;
        private float nativeAdrenaline;
        private bool hasReadFrame;
        private string? lastHeardAudio;
        private float lastHeardAudioTime;
        private string visionTargetSummary = "none";
        private readonly float[] spectrumBuffer = new float[512];
        private AudioSource? winningAudioSource;
        private readonly List<AudioSource> nearbyAudioSources = [];
        private readonly HashSet<AudioSource> sampledAudioSources = [];
        private const int MaxAudioSourcesPerSample = 64;
        // Threat transients are latched by events so a 100 ms muzzle flash is
        // not lost between 4-10 Hz sensor reads. They decay per read, not per
        // frame, and never allocate.
        private const float ThreatHearingRadiusScale = 3f;
        // A gunshot is audible well beyond the visual range, so the hearing
        // radius has a floor independent of the (configurable) vision radius.
        private const float MinHearingRadius = 24f;
        private const float WeaponAimMinCosine = .75f;
        private const float WeaponAimMaxCosine = .94f;
        private float sensorMuzzleCue, sensorMuzzleAudio, sensorMuzzleBearing;
        private float sensorMuzzleDirection;
        private bool sensorMuzzleDirectionValid;
        private float sensorBlastPressure, sensorBlastFlash, sensorBlastDirection;
        private float sensorHearingDamp, sensorVisionDamp;
        private bool sensorBlinkOn, hasSensorBlink, sensorBlinkCandidate;
        private float sensorBlinkStrength;
        private bool sensorsSuspended;
        private float lastSensorTime;
        private Vector2 sensorOrigin;
        private Vector3 sensorFacing;
        private bool sensorFacingValid;
        private readonly Dictionary<string, LiquidReading> liquidReadings = new(StringComparer.Ordinal);
        private int readableLiquidContainers;
        private int invalidLiquidReadings;
        public bool IsUsable { get { return person != null && LimbCount > 0; } }
        public bool HasSample => hasReadFrame;
        public bool IsTerminal { get { return hasReadFrame && (lastFrame.BrainDead || (lastFrame.HealthValid && !lastFrame.Alive)); } }
        public bool IsBrainDead { get { return hasReadFrame && lastFrame.BrainDead; } }
        public string CapabilitySummary { get { return "walk=" + (person != null) + " limbs=" + LimbCount + " capable=" + DrivenLimbCount + "/" + LimbCount + " grip=optional sensors=" + SensorSummary; } }
        public Transform StatusAnchor { get { return FindStatusAnchor(); } }
        public string LiveState { get { return GetLiveState(); } }
        public string LiveSignal { get { return GetLiveSignal(); } }
        public float LiveSignalValue { get { return GetLiveSignalValue(); } }
        public float LiveThreat { get { return GetLiveThreat(); } }
        public string LiveBodySummary
        {
            get
            {
                return "BODY:\n  native-hp=" + (lastFrame.HealthValid ? lastFrame.Health.ToString("0.00") : Unknown) + "  limb-damage=" + (lastFrame.DamageValid ? lastFrame.Damage.ToString("0.00") : Unknown) + "  damage-event=" + lastFrame.DamageEvent.ToString("0.0000") + "  pain=" + lastFrame.Pain.ToString("0.00") + "  shock=" + lastFrame.Shock.ToString("0.00") + "\n  oxygen=" + (lastFrame.OxygenValid ? lastFrame.Oxygen.ToString("0.00") : Unknown) + "  conscious=" + (lastFrame.ConsciousnessValid ? lastFrame.Consciousness.ToString("0.00") : Unknown) + "  unconscious=" + (lastFrame.ConsciousnessValid ? lastFrame.Unconscious.ToString("0.00") : Unknown) + "  adrenaline(raw)=" + (IsFinite(nativeAdrenaline) ? nativeAdrenaline.ToString("0.00") : Unknown) + "  adrenaline(normalized)=" + lastFrame.Adrenaline.ToString("0.00") + "\n  heartbeat=" + lastFrame.Heartbeat.ToString("0.00") + "  velocity=" + lastFrame.Velocity.ToString("0.00") + "  velocity-xy(native rigidbody)=" + (lastFrame.VelocityValid ? lastFrame.VelocityX.ToString("0.00") + "," + lastFrame.VelocityY.ToString("0.00") : Unknown) + "  angular-velocity(native)=" + (lastFrame.AngularVelocityValid ? lastFrame.AngularVelocity.ToString("0.0") + " deg/s" : Unknown) + "  falling=" + lastFrame.Fall.ToString("0.00") + "\n  rotation=" + lastFrame.Rotation.ToString("0.00") + "  tilt(native angle proxy)=" + (lastFrame.TiltValid ? lastFrame.SignedTilt.ToString("0.00") : Unknown) + "  balance=" + lastFrame.Balance.ToString("0.00") + "  proprioception(proxy)=" + lastFrame.Proprioception.ToString("0.00") + "\n  joint-reading position=" + (lastFrame.JointSensingValid ? lastFrame.JointPosition.ToString("0.00") : Unknown) + "  motion=" + (lastFrame.JointSensingValid ? lastFrame.JointMotion.ToString("0.00") : Unknown) + "  brain=" + BrainSummary;
            }
        }
        public string LiveInjurySummary
        {
            get
            {
                return "INJURY:\n  bleeding=" + lastFrame.Bleeding.ToString("0.00") + "  internal=" + lastFrame.InternalBleeding.ToString("0.00") + "  wounds=" + lastFrame.Wounds.ToString("0.00") + "  max-limb-blood-drop(observed peak)=" + (lastFrame.BloodValid ? lastFrame.Blood.ToString("0.00") : Unknown) + "\n  blood/native limb min-max=" + (lastFrame.BloodSampleCount > 0 ? lastFrame.NativeBloodMinimum.ToString("0.0000") + " / " + lastFrame.NativeBloodMaximum.ToString("0.0000") : Unknown) + "  readable=" + lastFrame.BloodSampleCount + "/" + lastFrame.BloodExpectedSamples + " (connected limbs; game units, not litres)\n  min-limb-health=" + (lastFrame.VitalityValid ? lastFrame.Vitality.ToString("0.00") : Unknown) + "  circulation=" + (lastFrame.CirculationValid ? lastFrame.Circulation.ToString("0.00") : Unknown) + "  limb-loss=" + lastFrame.LimbLoss.ToString("0.00") + "  breakage=" + lastFrame.Breakage.ToString("0.00") + "  disconnected=" + lastFrame.Disconnected.ToString("0.00") + "\n  joint-stress=" + lastFrame.JointStress.ToString("0.00") + "  paralysis=" + lastFrame.Paralysis.ToString("0.00") + "  numbness=" + lastFrame.Numbness.ToString("0.00") + "\n  lung-damage=" + lastFrame.LungDamage.ToString("0.00") + "  zombie(native)=" + lastFrame.Infection.ToString("0.00") + "  brain-damage=" + lastFrame.BrainDamage.ToString("0.00") + "  seizure=" + lastFrame.Seizure.ToString("0.00") + "  frozen=" + lastFrame.Frozen.ToString("0.00");
            }
        }
        public string LiveEnvironmentSummary
        {
            get
            {
                return "ENVIRONMENT:\n  fire=" + lastFrame.Fire.ToString("0.00") + "  lava=" + lastFrame.Lava.ToString("0.00") + "  acid=" + lastFrame.AcidExposure.ToString("0.00") + "  burn=" + lastFrame.BurnProgress.ToString("0.00") + "\n  heat=" + lastFrame.Heat.ToString("0.00") + "  cold=" + lastFrame.Cold.ToString("0.00") + "  ambient-heat=" + lastFrame.AmbientHeat.ToString("0.00") + "  ambient-cold=" + lastFrame.AmbientCold.ToString("0.00") + "  light(total proxy)=" + (lastFrame.LightValid ? lastFrame.Light.ToString("0.00") : Unknown) + "\n  ambient-light=" + (lastFrame.LightValid ? lastFrame.AmbientLight.ToString("0.00") : Unknown) + "  local-light-proxy=" + lastFrame.LocalLight.ToString("0.00") + "  contributing-light-sprites=" + lastFrame.LocalLightSources + "  light-scan=" + (lastFrame.LocalLightLimited ? "partial" : "nearby only") + "\n  nearby=" + lastFrame.Nearby.ToString("0.00") + "  direction=" + lastFrame.NearbyDirection.ToString("0.00") + "  vision=" + lastFrame.Vision.ToString("0.00") + "  direction-world-x=" + (lastFrame.VisionDirectionValid ? lastFrame.VisionDirection.ToString("0.00") : Unknown) + "  approach proxy=" + lastFrame.VisualApproach.ToString("0.00") + "  target=" + visionTargetSummary + "\n  audio-scan=" + (lastFrame.SoundLimited ? "partial" : "nearby only") + "\n  sound=" + lastFrame.Sound.ToString("0.00") + "  direction-world-x=" + (lastFrame.SoundDirectionValid ? lastFrame.SoundDirection.ToString("0.00") : Unknown) + "  impact=" + lastFrame.Impact.ToString("0.00") + "  vibration=" + lastFrame.Vibration.ToString("0.00") + "  projectile=" + lastFrame.Projectile.ToString("0.00") + "\n  touch=" + lastFrame.Touch.ToString("0.00") + "  contact/held=" + lastFrame.PhysicalContact.ToString("0.00") + "  wet=" + lastFrame.Wetness.ToString("0.00") + "\n  underwater=" + lastFrame.UnderWater.ToString("0.00") + "  submerged-hypoxia=" + lastFrame.SubmergedHypoxia.ToString("0.00") + "  water-depth=" + (lastFrame.WaterDepthValid ? lastFrame.WaterDepth.ToString("0.00") : Unknown) + "  at-surface=" + (lastFrame.WaterDepthValid ? lastFrame.WaterSurface.ToString("0.00") : Unknown) + "  liquid=" + lastFrame.LiquidExposure.ToString("0.00") + "\n  hazard-exposure=" + lastFrame.LiquidHazard.ToString("0.00") + "  sedative-exposure=" + lastFrame.LiquidSedation.ToString("0.00") + "  stimulant-exposure=" + lastFrame.LiquidStimulation.ToString("0.00") + "\n  restorative-exposure=" + lastFrame.LiquidHealing.ToString("0.00") + "  painkiller=" + lastFrame.LiquidPainkiller.ToString("0.00") + "  other-exposure=" + lastFrame.LiquidOther.ToString("0.00") + "  water-liquid=" + lastFrame.LiquidWater.ToString("0.00") + "  charge=" + lastFrame.Charge.ToString("0.00") + "\n  stabbed=" + lastFrame.Stabbed.ToString("0.00") + "  weightless=" + lastFrame.Weightless.ToString("0.00") + "  sliding=" + lastFrame.Sliding.ToString("0.00") +
                    "\nFOOD CUES (gameplay; stock Pumpkin):\n  nearby=" + (lastFrame.FoodCuesValid ? lastFrame.FoodNearbyCue.ToString("0.00") : "unavailable") + "  head-contact=" + (lastFrame.FoodCuesValid ? lastFrame.FoodContactCue.ToString("0.00") : "unavailable") + "\n  Proximity includes walls; no measured smell, taste or eating.\n  region-touch(head/arms/legs/core)=" + (lastFrame.RegionalTouchValid ? lastFrame.TouchHead.ToString("0.00") + "/" + lastFrame.TouchArms.ToString("0.00") + "/" + lastFrame.TouchLegs.ToString("0.00") + "/" + lastFrame.TouchCore.ToString("0.00") : Unknown) +
                    "\n  head-facing-world-deg=" + (lastFrame.GazeValid ? lastFrame.GazeHeadingDegrees.ToString("0.0") : Unknown) + "  view=frontal 180 deg" + "\n  target-bearing-head-deg=" + (lastFrame.VisionHeadBearingValid ? lastFrame.VisionHeadBearingDegrees.ToString("0.0") : Unknown) + "  vision-scan=" + (lastFrame.VisionLimited ? "partial" : "nearby only") + "\n  view bands CW2/CW1/front/CCW1/CCW2=" + (lastFrame.VisualFieldValid ? lastFrame.ViewClockwiseOuter.Strength.ToString("0.00") + "/" + lastFrame.ViewClockwiseInner.Strength.ToString("0.00") + "/" + lastFrame.ViewFront.Strength.ToString("0.00") + "/" + lastFrame.ViewCounterclockwiseInner.Strength.ToString("0.00") + "/" + lastFrame.ViewCounterclockwiseOuter.Strength.ToString("0.00") : Unknown) + " (object proxies)" + "\n  nearest visual bounds geometry=" + (lastFrame.VisualGeometryValid ? "size " + lastFrame.VisualAngularSize.ToString("0.0") + " deg; expansion " + lastFrame.VisualExpansion.ToString("0.0") + " deg/s; sweep " + lastFrame.VisualAngularSpeed.ToString("0.0") + " deg/s" : Unknown) +
                    "\n  source spectrum energy (below 100 / 100+ Hz)=" + (lastFrame.SoundSpectrumValid ? lastFrame.SoundLow.ToString("0.00") + " / " + lastFrame.SoundHigh.ToString("0.00") : "unavailable; broad playback proxy") +
                    "\n  threat: weapon=" + lastFrame.WeaponCue.ToString("0.00") + (lastFrame.WeaponCueValid ? "" : " (unseen)") + "  aim=" + lastFrame.WeaponAim.ToString("0.00") +
                    "  explosive=" + lastFrame.ExplosiveCue.ToString("0.00") + (lastFrame.ExplosiveCueValid ? "" : " (unseen)") + "  fuse=" + lastFrame.ExplosiveFuse.ToString("0.00") +
                    "  muzzle=" + lastFrame.MuzzleCue.ToString("0.00") + "  blast=" + lastFrame.BlastPressure.ToString("0.00") +
                    "  hearing-damp=" + lastFrame.HearingDamp.ToString("0.00") + "  vision-damp=" + lastFrame.VisionDamp.ToString("0.00");
            }
        }
        public string LiveLiquidSummary
        {
            get
            {
                if (!hasReadFrame) return "CIRCULATING LIQUIDS: not sampled";
                var summary = new StringBuilder("CIRCULATING LIQUIDS\nHighest fraction in any tracked limb (including detached limbs).\nExposure categories are adapter mappings, not measured effect strength.");
                if (liquidReadings.Count == 0)
                {
                    summary.Append(readableLiquidContainers == 0 ? "\n  unknown: no readable circulation" : "\n  none detected");
                }
                else
                {
                    var names = new List<string>(liquidReadings.Keys);
                    names.Sort(StringComparer.Ordinal);
                    foreach (var name in names)
                    {
                        var reading = liquidReadings[name];
                        summary.Append("\n  ").Append(name).Append(": ").Append((reading.Fraction * 100f).ToString("0.0")).Append("% (").Append(reading.Kind).Append(')');
                    }
                }
                if (invalidLiquidReadings > 0) summary.Append("\n  Incomplete: invalid/unavailable liquid readings skipped.");
                return summary.ToString();
            }
        }
        public string LiveAudioSummary
        {
            get
            {
                var current = "none";
                if (!hasReadFrame)
                {
                    current = "not sampled";
                }
                else if (lastFrame.Sound > 0f)
                {
                    current = "detected";
                }
                if (lastHeardAudio == null) return "AUDIO (LATEST SAMPLE): " + current + "\nNo external audio detected yet.";
                var age = Mathf.Max(0f, Time.realtimeSinceStartup - lastHeardAudioTime);
                return "AUDIO (LATEST SAMPLE): " + current + "\nLAST HEARD: " + age.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) +
                    " seconds ago (real time)\n  " + lastHeardAudio.Replace(" d=", "\n  distance at detection=").Replace(" signal=", "\n  signal at detection=").Replace(" volume=", "\n  volume at detection=");
            }
        }
        public string LiveLimbSummary
        {
            get
            {
                var summary = "LIMBS: total=" + LimbCount + " driveable=" + DrivenLimbCount + "/" + LimbCount + " lost=" + LostLimbCount + "/" + LimbCount + " submitted=" + appliedLimbCount + " walk-request=" + appliedWalk.ToString("0.00") +
                    "\nJoint target limit=" + (jointSpeedValid ? jointSpeedLimit.ToString("0.0") + " deg/s" : "invalid (stopped)") + "; native walking gate=0.50.";
                if (IsTerminal)
                {
                    return summary + "\nCONTROL: stopped (" + (IsBrainDead ? "brain dead" : "dead") + "; per-limb capability suppressed)";
                }

                return summary + "\nEXCLUDED:\n  " + ExcludedLimbSummary.Replace(",", "\n  ");
            }
        }
        public string LiveMotorSummary
        {
            get
            {
                return "HUMAN ADAPTATION REQUEST:\n  walk=" + lastMotorCommand.Walk.ToString("0.00") +
                    "  arms=" + lastMotorCommand.LeftArm.ToString("0.00") + "/" + lastMotorCommand.RightArm.ToString("0.00") +
                    "  legs=" + lastMotorCommand.LeftLeg.ToString("0.00") + "/" + lastMotorCommand.RightLeg.ToString("0.00") +
                    "  head=" + lastMotorCommand.Head.ToString("0.00") + "  core=" + lastMotorCommand.Core.ToString("0.00") +
                    "\n  freeze=" + lastMotorCommand.Freeze.ToString("0.00") +
                    "  chemistry(heal/stimulate/calm/extinguish)=" + lastMotorCommand.Heal.ToString("0.00") + "/" +
                    lastMotorCommand.Stimulate.ToString("0.00") + "/" + lastMotorCommand.Calm.ToString("0.00") + "/" + lastMotorCommand.Extinguish.ToString("0.00");
            }
        }
        private string ExcludedLimbSummary
        {
            get
            {
                var excluded = new List<string>();
                foreach (var controller in limbControllers)
                {
                    var diagnostic = controller == null ? "missing-controller" : controller.DiagnosticSummary;
                    if (!String.IsNullOrEmpty(diagnostic) && diagnostic != null) excluded.Add(diagnostic);
                }

                return excluded.Count == 0 ? "none" : String.Join(",", excluded);
            }
        }
        private int LimbCount
        {
            get
            {
                var count = 0;
                for (var i = 0; i < limbs.Count; i++)
                {
                    if (limbs[i] != null) count++;
                }

                return count;
            }
        }
        private int LostLimbCount
        {
            get
            {
                var count = 0;
                for (var i = 0; i < limbs.Count; i++)
                {
                    if (IsLostLimb(limbs[i])) count++;
                }

                return count;
            }
        }
        private int DrivenLimbCount
        {
            get
            {
                if (limbControllers == null)
                {
                    return 0;
                }

                var count = 0;
                for (var i = 0; i < limbControllers.Count; i++)
                {
                    var controller = limbControllers[i];
                    if (controller != null && controller.CanDrive) count++;
                }

                return count;
            }
        }
        private string SensorSummary { get { return "health=" + (lastFrame.HealthValid ? lastFrame.Health.ToString("0.00") : Unknown) + " damage=" + (lastFrame.DamageValid ? lastFrame.Damage.ToString("0.00") : Unknown) + " pain=" + lastFrame.Pain.ToString("0.00") + " fire=" + lastFrame.Fire.ToString("0.00") + " shock=" + lastFrame.Shock.ToString("0.00") + " oxygen=" + (lastFrame.OxygenValid ? lastFrame.Oxygen.ToString("0.00") : Unknown) + " nearby=" + lastFrame.Nearby.ToString("0.00") + " liquid=" + lastFrame.LiquidExposure.ToString("0.00"); } }

        public PeoplePlaygroundPersonAdapter(GameObject root, float visionRadius, Action<float> reportCollision, Action<float>? reportProjectile = null)
        {
            this.root = root ?? throw new ArgumentNullException(nameof(root));
            this.visionRadius = IsFinite(visionRadius) ? Mathf.Clamp(visionRadius, 1f, 30f) : 8f;
            this.reportCollision = reportCollision;
            this.reportProjectile = reportProjectile;
            person = root.GetComponent<PersonBehaviour>();
            // Catalog identity is stable for this controller's lifetime; avoid
            // repeated Resources fallback scans when a custom install lacks it.
            pumpkinAsset = ModAPI.FindSpawnable("Pumpkin");
            RefreshLimbs(true);
            // Global shot event: no per-firearm subscription and no Harmony.
            ModAPI.OnGunShot += HandleGunShot;
        }

        private void RefreshLimbs(bool forceDiscovery = false)
        {
            for (var i = limbs.Count - 1; i >= 0; i--)
            {
                if (limbs[i] == null)
                {
                    if (!ReferenceEquals(limbs[i], null)) healthSamples.Remove(limbs[i]);
                    limbControllers[i].Stop();
                    limbMembership.Remove(limbs[i]);
                    limbs.RemoveAt(i);
                    limbControllers.RemoveAt(i);
                }
            }

            if (root == null) return;
            limbDiscoverySamples++;
            var hierarchyChanged = root.transform.childCount != lastRootChildCount;
            var personListChanged = person != null && person.Limbs != null && HasUnregisteredLimb(person.Limbs);
            if (!forceDiscovery && !hierarchyChanged && !personListChanged && limbDiscoverySamples < LimbDiscoveryRefreshSamples) return;
            limbDiscoverySamples = 0;
            lastRootChildCount = root.transform.childCount;
            root.GetComponentsInChildren(true, discoveredLimbs);
            foreach (var limb in discoveredLimbs) RegisterLimb(limb);
            if (person != null && person.Limbs != null)
            {
                foreach (var limb in person.Limbs) RegisterLimb(limb);
            }
        }

        private void RegisterLimb(LimbBehaviour limb)
        {
            if (limb == null || !limbMembership.Add(limb)) return;
            limbs.Add(limb);
            limbControllers.Add(new PersonConnectomeLimbController(limb, root.transform));
            AttachProbe(limb.gameObject, root.transform, reportCollision, reportProjectile, () => IsConnectedLimb(limb));
        }

        private bool HasUnregisteredLimb(IList<LimbBehaviour> candidates)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                var limb = candidates[i];
                if (limb != null && !limbMembership.Contains(limb)) return true;
            }

            return false;
        }

        public void UpdateVisionRadius(float value)
        {
            visionRadius = IsFinite(value) ? Mathf.Clamp(value, 1f, 30f) : 8f;
        }

        private void AttachProbe(GameObject limbObject, Transform ownerRoot, Action<float> reportCollision, Action<float>? reportProjectile, Func<bool> isConnected)
        {
            var probe = limbObject.GetComponent<PersonConnectomeLimbProbe>() ?? limbObject.AddComponent<PersonConnectomeLimbProbe>();

            probe.OwnerRoot = ownerRoot;
            probe.IsOwned = IsOwnTransform;
            probe.IsConnected = isConnected;
            probe.Report = reportCollision;
            probe.ReportProjectile = reportProjectile;
        }

        private Transform FindStatusAnchor()
        {
            if (limbs != null)
            {
                foreach (var limb in limbs)
                {
                    if (IsConnectedLimb(limb) && limb.HasBrain)
                    {
                        return limb.transform;
                    }
                }
            }

            return root.transform;
        }

        private string GetLiveState()
        {
            if (!IsUsable)
            {
                return "OFFLINE";
            }

            if (!hasReadFrame)
            {
                return "INITIALIZING";
            }

            if (IsBrainDead)
            {
                return "BRAIN DEAD";
            }

            if (!lastFrame.HealthValid) return "INVALID DATA";

            if (IsTerminal)
            {
                return "DEAD";
            }

            if (!lastFrame.ConsciousnessValid)
            {
                return "DATA LIMITED";
            }

            if (lastFrame.Consciousness <= .8f)
            {
                return "UNCONSCIOUS";
            }

            if (lastFrame.LiquidSedation > .05f)
            {
                return "SEDATIVE EXPOSURE";
            }

            if (lastFrame.BrainDamage > .05f)
            {
                return "BRAIN INJURED";
            }

            if (LiveThreat > .05f)
            {
                return "BODY THREAT";
            }

            if (lastFrame.Sound > .05f || lastFrame.Impact > ContactImpactAlertThreshold)
            {
                return "ALERT";
            }

            if (lastFrame.Nearby > .05f || lastFrame.LiquidExposure > .05f || lastFrame.Touch > .05f || lastFrame.PhysicalContact > .05f)
            {
                return "SENSING";
            }

            return "CALM";
        }

        private string GetLiveSignal() => SelectLiveSignal().Name;
        private float GetLiveSignalValue() => SelectLiveSignal().Value;

        // Keep label and value together. Prioritize critical state, then body hazards,
        // then informative environmental cues (proximity must not hide playing audio).
        private LiveReading SelectLiveSignal()
        {
            if (!hasReadFrame) return new LiveReading("NO DATA", 0f);
            if (IsBrainDead) return new LiveReading("BRAIN DEATH", 1f);
            if (!lastFrame.HealthValid) return new LiveReading("INVALID HEALTH", 0f);
            if (IsTerminal) return new LiveReading("DEATH", 1f);
            return SelectHazardSignal() ?? SelectEnvironmentSignal() ?? SelectBodySignal() ?? SelectContactSignal() ??
                (lastFrame.Velocity > .05f ? new LiveReading("SELF-MOTION", lastFrame.Velocity) : new LiveReading("NONE", 0f));

        }
        private LiveReading? SelectHazardSignal()
        {
            if (lastFrame.BrainDamage > .05f) return new LiveReading("BRAIN INJURY", lastFrame.BrainDamage);
            if (lastFrame.AcidExposure > .05f) return new LiveReading("ACID", lastFrame.AcidExposure);
            if (lastFrame.Infection > .05f) return new LiveReading("NATIVE ZOMBIE STATE", lastFrame.Infection);
            if (lastFrame.LiquidHazard > .05f) return new LiveReading("HAZARDOUS LIQUID", lastFrame.LiquidHazard);
            var fire = Mathf.Max(lastFrame.Fire, lastFrame.Lava);
            if (fire > .05f) return new LiveReading("FIRE/LAVA", fire);
            if (lastFrame.SubmergedHypoxia > .05f) return new LiveReading("SUBMERGED HYPOXIA", lastFrame.SubmergedHypoxia);
            if (lastFrame.OxygenValid && lastFrame.Oxygen < .95f) return new LiveReading("LOW OXYGEN", 1f - lastFrame.Oxygen);
            return null;
        }

        private LiveReading? SelectBodySignal()
        {
            var injury = Mathf.Max(lastFrame.Pain, Mathf.Max(lastFrame.Damage, lastFrame.Bleeding));
            if (injury > .05f) return new LiveReading("PAIN/INJURY", injury);
            if (lastFrame.LiquidSedation > .05f) return new LiveReading("SEDATIVE EXPOSURE", lastFrame.LiquidSedation);
            if (lastFrame.Adrenaline > .05f) return new LiveReading("NATIVE ADRENALINE", lastFrame.Adrenaline);
            if (lastFrame.LiquidStimulation > .05f) return new LiveReading("STIMULANT EXPOSURE", lastFrame.LiquidStimulation);
            if (lastFrame.LiquidHealing > .05f) return new LiveReading("RESTORATIVE EXPOSURE", lastFrame.LiquidHealing);
            return null;
        }

        private LiveReading? SelectEnvironmentSignal()
        {
            if (lastFrame.AmbientHeat > .05f) return new LiveReading("AMBIENT HEAT", lastFrame.AmbientHeat);
            if (lastFrame.AmbientCold > .05f) return new LiveReading("AMBIENT COLD", lastFrame.AmbientCold);
            if (lastFrame.Heat > .05f) return new LiveReading("HEAT", lastFrame.Heat);
            if (lastFrame.Cold > .05f) return new LiveReading("COLD", lastFrame.Cold);
            var shock = Mathf.Max(lastFrame.Shock, lastFrame.Charge);
            if (shock > .05f) return new LiveReading("SHOCK", shock);
            return null;
        }

        private LiveReading? SelectContactSignal()
        {
            if (lastFrame.Fall > .05f) return new LiveReading("FALLING", lastFrame.Fall);
            if (lastFrame.Projectile > .05f) return new LiveReading("PROJECTILE", lastFrame.Projectile);
            if (lastFrame.Sound > .05f) return new LiveReading("OBJECT AUDIO", lastFrame.Sound);
            if (lastFrame.Vision > .05f) return new LiveReading("VISION", lastFrame.Vision);
            if (lastFrame.Impact > ContactImpactAlertThreshold) return new LiveReading("CONTACT IMPACT", lastFrame.Impact);
            if (lastFrame.Nearby > .05f) return new LiveReading("NEARBY", lastFrame.Nearby);
            var contact = Mathf.Max(lastFrame.Touch, lastFrame.PhysicalContact);
            if (contact > .05f) return new LiveReading("CONTACT", contact);
            if (lastFrame.UnderWater > .05f) return new LiveReading("UNDERWATER", lastFrame.UnderWater);
            if (lastFrame.LiquidWater > .05f) return new LiveReading("INTERNAL WATER", lastFrame.LiquidWater);
            if (lastFrame.LiquidExposure > .05f) return new LiveReading("LIQUID EXPOSURE", lastFrame.LiquidExposure);
            return lastFrame.Wetness > .05f ? new LiveReading("WETNESS", lastFrame.Wetness) : null;
        }

        private struct LiveReading
        {
            public readonly string Name;
            public readonly float Value;
            public LiveReading(string name, float value) { Name = name; Value = value; }
        }

        private float GetLiveThreat()
        {
            return Mathf.Clamp01(lastFrame.Pain + lastFrame.Damage + lastFrame.Bleeding + lastFrame.Fire + lastFrame.Heat + lastFrame.Cold + lastFrame.AmbientHeat + lastFrame.AmbientCold + lastFrame.Shock + lastFrame.SubmergedHypoxia + lastFrame.AcidExposure + lastFrame.LiquidHazard + lastFrame.Lava + lastFrame.BrainDamage + lastFrame.Seizure + lastFrame.Frozen + lastFrame.LimbLoss + lastFrame.Breakage + lastFrame.Disconnected + lastFrame.Fall + lastFrame.Projectile);
        }

        private string BrainSummary
        {
            get
            {
                if (!hasReadFrame)
                {
                    return Unknown;
                }

                if (IsBrainDead)
                {
                    return "dead";
                }

                return lastFrame.BrainDamage > .05f ? "injured" : "ok";
            }
        }

        public void RegisterCollision(float magnitude)
        {
            var signal = Unit(magnitude / 20f);
            collision = Mathf.Max(collision, signal);
            vibration = Mathf.Max(vibration, signal);
        }

        public void RegisterProjectile(float magnitude)
        {
            projectile = Mathf.Max(projectile, Unit(magnitude / 20f));
        }

        public SensoryFrame Read()
        {
            liquidReadings.Clear();
            readableLiquidContainers = 0;
            invalidLiquidReadings = 0;
            RefreshLimbs();
            if (!IsUsable)
            {
                healthSamples.Clear();
                winningAudioSource = null;
                lastFrame = new SensoryFrame();
                hasReadFrame = true;
                return lastFrame;
            }

            var frame = ReadPersonState();
            var audioSourceSummary = "none";
            winningAudioSource = null;
            visionTargetSummary = "none";
            ReadLimbHealth(ref frame, out var healthSum, out var healthCount, out var trackedLimbCount, out var lostLimbCount);

            frame.LimbLoss = trackedLimbCount == 0 ? 0f : (float)lostLimbCount / trackedLimbCount;
            frame.DamageValid = healthCount > 0;
            frame.Damage = frame.DamageValid ? 1f - healthSum / healthCount : 0f;
            frame.Fall = ReadFalling(frame.Touch > .05f || person.IsTouchingFloor);
            frame.Proprioception = Mathf.Clamp01(frame.Velocity * .35f + frame.Rotation * .25f + frame.Balance * .25f + frame.JointStress * .15f);
            ReadCerebellarError(ref frame);
            ApplyCollision(ref frame);
            ReadNearby(ref frame, ref audioSourceSummary);
            // Pain localization: the last damage source is the nearest collider
            // bearing; the region defaults to head (0) until a better sensor
            // exists. This is a sensory routing, not a behavior branch.
            if (frame.Pain > .5f || frame.DamageEvent > 0f)
            {
                frame.PainSourceValid = frame.Nearby > 0f;
                frame.PainBearing = frame.NearbyDirection;
                frame.PainRegion = 0;
            }
            else
            {
                frame.PainSourceValid = false;
                frame.PainBearing = 0f;
                frame.PainRegion = 0;
            }
            ReadThreatTransients(ref frame);
            ReadWinningSpectrum(ref frame);
            // Display history only. The next sensory frame still contains zero
            // sound as soon as current playback is absent or filtered out.
            if (frame.Sound > 0f)
            {
                lastHeardAudio = audioSourceSummary;
                lastHeardAudioTime = Time.realtimeSinceStartup;
            }
            frame.BrainDead = person.Braindead;
            frame.HealthValid = IsFinite(person.AverageHealth);
            frame.Alive = frame.HealthValid && !person.Braindead && !HasZeroHealth(person.AverageHealth);
            if (!frame.Alive)
            {
                healthSamples.Clear();
                frame.DamageEvent = 0f;
            }
            frame.SubmergedHypoxia = frame.OxygenValid ? frame.UnderWater * (1f - frame.Oxygen) : 0f;
            ReadWaterDepth(ref frame);
            lastFrame = frame;
            hasReadFrame = true;
            return frame;
        }

        private void ReadLimbHealth(ref SensoryFrame frame, out float healthSum, out int healthCount, out int trackedLimbCount, out int lostLimbCount)
        {
            healthSum = 0f;
            healthCount = 0;
            trackedLimbCount = 0;
            lostLimbCount = 0;
            for (var index = 0; index < limbs.Count; index++)
            {
                var limb = limbs[index];
                if (limb == null) continue;
                trackedLimbCount++;
                var controller = index < limbControllers.Count ? limbControllers[index] : null;
                var health = ReadLimb(ref frame, limb, controller, out var healthValid, out var connected);
                if (healthValid && connected)
                {
                    healthSum += health;
                    healthCount++;
                }
                if (IsLostLimb(limb)) lostLimbCount++;
            }
        }

        // Efference copy: the mapper's last applied walking request compared
        // with the body's achieved horizontal motion. The one-sample delay is
        // intentional, because this is a command-versus-outcome comparison.
        private void ReadCerebellarError(ref SensoryFrame frame)
        {
            var commanded = IsFinite(lastMotorCommand.Walk) ? Mathf.Clamp(lastMotorCommand.Walk, -1f, 1f) : 0f;
            var achieved = frame.VelocityValid ? Mathf.Clamp(frame.VelocityX * 2f, -1f, 1f) : 0f;
            frame.CerebellarError = Mathf.Clamp01(Mathf.Abs(commanded - achieved) * .5f);
        }

        private float ReadFalling(bool floorContact)
        {
            if (floorContact || root == null)
            {
                return 0f;
            }

            var maximumDownwardSpeed = 0f;
            for (var i = 0; i < limbs.Count; i++)
            {
                var limb = limbs[i];
                if (!IsConnectedLimb(limb)) continue;
                var downwardSpeed = GetDownwardSpeed(limb);
                if (IsFinite(downwardSpeed) && downwardSpeed > maximumDownwardSpeed) maximumDownwardSpeed = downwardSpeed;
            }

            return Mathf.Clamp01(maximumDownwardSpeed / 12f);
        }

        private static float GetDownwardSpeed(LimbBehaviour limb)
        {
            var body = limb?.PhysicalBehaviour?.rigidbody;
            return body != null && IsFinite(body.velocity.y) ? Mathf.Max(0f, -body.velocity.y) : 0f;
        }

        public void Apply(FlyMotorCommand command, bool chemistry, float jointSpeedDegreesPerSecond, float walkingRequestGain, float elapsedSeconds)
        {
            Apply(motorMapper.Map(command, lastFrame, elapsedSeconds), chemistry, jointSpeedDegreesPerSecond, walkingRequestGain, elapsedSeconds);
        }

        internal void Apply(PersonMotorCommand command, bool chemistry)
        {
            Apply(command, chemistry, 30f, 2f, .05f);
        }

        internal void Apply(PersonMotorCommand command, bool chemistry, float jointSpeedDegreesPerSecond, float walkingRequestGain)
        {
            Apply(command, chemistry, jointSpeedDegreesPerSecond, walkingRequestGain, .05f);
        }

        internal void Apply(PersonMotorCommand command, bool chemistry, float jointSpeedDegreesPerSecond, float walkingRequestGain, float elapsedSeconds)
        {
            lastMotorCommand = command;
            hasAppliedControl = true;
            appliedLimbCount = 0;
            jointSpeedValid = IsFinite(jointSpeedDegreesPerSecond);
            if (!IsUsable || !hasReadFrame || !lastFrame.Alive || !lastFrame.ConsciousnessValid || lastFrame.Consciousness <= .8f ||
                !IsFinite(command.Freeze) || command.Freeze >= .5f || command.Shutdown >= 2)
            {
                jointSpeedLimit = jointSpeedValid ? Mathf.Clamp(jointSpeedDegreesPerSecond, 0f, 120f) : 0f;
                StopActuators();
                return;
            }

            // Native walking selects a pose only at |request| >= .5. Convert
            // neural amplitude explicitly, retaining zero and its sign and
            // capping the result at the ordinary unit walking request.
            var walk = ResolveWalkingRequest(command, walkingRequestGain);
            walkingIntent = walk;
            walkingIntentActive = Mathf.Abs(walk) > .001f;
            ApplyWalking(walk);
            var chemistryElapsed = ElapsedSeconds(elapsedSeconds);
            // In water the native Swimming pose would otherwise own every
            // joint: it is written at .5 influence every fixed update, while a
            // neural command arrives at .15-.3 and would lose. The brain takes
            // the motors while it is driving a submerged body, and gains the
            // influence and joint speed it needs to actually move limbs
            // against water drag. The requested speeds still come only from
            // the decoded populations.
            var waterDriving = lastFrame.UnderWater > .5f && !command.MotionStopRequested;
            var influenceScale = waterDriving ? WaterMotorInfluenceScale : 1f;
            var jointSpeed = waterDriving ? Mathf.Max(jointSpeedDegreesPerSecond, WaterJointSpeedDegreesPerSecond) : jointSpeedDegreesPerSecond;
            jointSpeedLimit = jointSpeedValid ? Mathf.Clamp(jointSpeed, 0f, 120f) : 0f;
            foreach (var controller in limbControllers)
            {
                if (!NeuralLimbControl)
                {
                    controller.SetNativePoseDriven(true);
                    controller.ApplyChemistry(command, chemistry, chemistryElapsed);
                    continue;
                }

                controller.SetNativePoseDriven(!waterDriving);
                if (command.MotionStopRequested)
                {
                    // A neural halt preserves a healthy limb's grip and
                    // chemistry, but it must not bypass the usual cleanup for
                    // a locally failed limb (broken, detached, paralysed, or
                    // otherwise unable to drive).
                    if (controller.CanDrive)
                    {
                        if (controller.ClearMotorTarget()) appliedLimbCount++;
                    }
                    else
                    {
                        controller.Stop();
                    }
                }
                else if (controller.Apply(command, jointSpeed, influenceScale)) appliedLimbCount++;
                controller.ApplyChemistry(command, chemistry, chemistryElapsed);
            }

            if (chemistry)
            {
                var adrenalineChange = (Unit(command.Stimulate) - Unit(command.Calm)) * ChemistryChangePerSecond * chemistryElapsed;
                if (adrenalineChange != 0f && IsFinite(person.AdrenalineLevel))
                    // Native Update clamps adrenaline to 0..20; only its neural input is unit-clamped.
                    person.AdrenalineLevel = Mathf.Clamp(person.AdrenalineLevel + adrenalineChange, 0f, 20f);
            }
        }

        public void RefreshWalkingRequest()
        {
            if (!walkingIntentActive) return;
            if (!IsUsable || !hasReadFrame || !lastFrame.Alive || !lastFrame.ConsciousnessValid || lastFrame.Consciousness <= .8f || !HasCurrentMovementPermission())
            {
                StopActuators();
                return;
            }

            ApplyWalking(walkingIntent);
        }

        private bool HasCurrentMovementPermission()
        {
            return person != null && !person.Braindead && IsFinite(person.AverageHealth) && person.AverageHealth > DeathHealthThreshold &&
                IsFinite(person.Consciousness) && person.Consciousness > .8f;
        }

        public void ResumeSensing()
        {
            // Re-enabling a controller reuses the adapter. Do not let the
            // suspension flag silently disable every later threat event.
            sensorsSuspended = false;
        }

        public void Suspend()
        {
            Stop();
            collision = 0f;
            vibration = 0f;
            projectile = 0f;
            sensorMuzzleCue = sensorMuzzleAudio = sensorBlastPressure = sensorBlastFlash = 0f;
            sensorMuzzleDirectionValid = false;
            sensorHearingDamp = sensorVisionDamp = 0f;
            sensorBlinkOn = sensorBlinkCandidate = false;
            hasSensorBlink = false;
            sensorsSuspended = true;
            hasReadFrame = false;
        }

        public void Stop()
        {
            healthSamples.Clear();
            motorMapper.Reset();
            StopActuators();
        }

        private void StopActuators()
        {
            // This is the authoritative safety stop used for terminal reads,
            // lost native movement permission, and explicit shutdown. A future
            // valid sample must not revive retained mapper filters, locomotion
            // mode, or an escape burst from before the stop.
            motorMapper.Reset();
            lastMotorCommand = default;
            // Unconscious/frozen bodies still receive sensor samples. Only an
            // actual sensing suspension or invalid/terminal read resets history.
            walkingIntent = 0f;
            walkingIntentActive = false;
            // A failed asset load never activates control. Disposing that adapter
            // must not clear native walking, joint or held-object state.
            if (!hasAppliedControl) return;
            appliedLimbCount = 0;
            ApplyWalking(0f);
            foreach (var controller in limbControllers)
            {
                // A safety stop returns the native pose animation to the limb,
                // otherwise a body stopped in water would keep the motors
                // unanimated until the pose changes.
                controller.SetNativePoseDriven(true);
                if (NeuralLimbControl) controller.Stop();
                else controller.StopNative();
            }
            hasAppliedControl = false;
        }

        public void Dispose()
        {
            ModAPI.OnGunShot -= HandleGunShot;
            Stop();
            sensorMuzzleCue = sensorBlastPressure = sensorBlastFlash = sensorHearingDamp = sensorVisionDamp = 0f;
            sensorMuzzleDirectionValid = false;
            sensorBlinkOn = false;
            hasSensorBlink = false;
            ResetComponentDiscoveryCache();
            foreach (var limb in limbs)
            {
                if (limb == null) continue;
                var probe = limb.GetComponent<PersonConnectomeLimbProbe>();
                if (probe != null && probe.OwnerRoot == root.transform)
                {
                    probe.Report = null;
                    probe.ReportProjectile = null;
                    probe.IsOwned = null;
                    probe.IsConnected = null;
                }
            }
        }

        private SensoryFrame ReadPersonState()
        {
            nativeAdrenaline = person.AdrenalineLevel;
            var frame = new SensoryFrame
            {
                Pain = Unit(person.PainLevel),
                Shock = Unit(person.ShockLevel),
                ConsciousnessValid = IsFinite(person.Consciousness),
                Consciousness = Unit(person.Consciousness),
                Adrenaline = Unit(person.AdrenalineLevel),
                OxygenValid = IsFinite(person.OxygenLevel),
                Oxygen = Unit(person.OxygenLevel),
                Health = Unit(person.AverageHealth),
                Fire = Unit(person.AverageFireIntensity),
                Wetness = Unit(person.AverageWetness),
                Velocity = Unit(person.AverageSpeed / 10f),
                Touch = person.IsTouchingFloor ? 1f : 0f,
                Light = Unit(RenderSettings.ambientLight.grayscale),
                AmbientLight = Unit(RenderSettings.ambientLight.grayscale),
                LightValid = IsFinite(RenderSettings.ambientLight.grayscale),
                Rotation = Unit(Mathf.Abs(person.AngleOffset) / 180f),
                TiltValid = IsFinite(person.AngleOffset),
                SignedTilt = IsFinite(person.AngleOffset) ? Mathf.Clamp(person.AngleOffset / 180f, -1f, 1f) : 0f,
                Balance = Unit(Mathf.Abs(person.BalanceOffset) / 10f),
                Heartbeat = Unit(person.Heartbeat),
                BrainDamage = person.BrainDamaged ? 1f : 0f,
                Seizure = Unit(person.SeizureTime / 5f),
                Vitality = 0f,
                Circulation = 0f,
                LiquidWater = 0f,
                // -1 = diffuse/unknown; a per-limb injury overwrites it with
                // the somatotopic region during the limb scan.
                NociceptiveRegion = -1
            };
            var anchor = FindStatusAnchor();
            var body = anchor?.GetComponent<Rigidbody2D>();
            frame.VelocityValid = body != null && IsFinite(body.velocity.x) && IsFinite(body.velocity.y);
            frame.VelocityZValid = body != null && IsFinite(body.velocity.y);
            frame.AngularVelocityValid = body != null && IsFinite(body.angularVelocity);
            frame.AngularVelocity = body != null && frame.AngularVelocityValid ? body.angularVelocity : 0f;
            if (body != null && frame.VelocityValid)
            {
                frame.VelocityX = Mathf.Clamp(body.velocity.x / 10f, -1f, 1f);
                frame.VelocityY = Mathf.Clamp(body.velocity.y / 10f, -1f, 1f);
                frame.VelocityZ = frame.VelocityY;
            }
            frame.BrainDamage = Mathf.Max(frame.BrainDamage, person.Braindead ? 1f : 0f);
            if (IsFinite(person.BrainDamagedTime))
            {
                frame.BrainDamage = Mathf.Max(frame.BrainDamage, Unit(person.BrainDamagedTime / 5f));
            }
            if (!frame.ConsciousnessValid)
            {
                frame.Consciousness = 0f;
            }

            frame.Unconscious = frame.ConsciousnessValid ? 1f - frame.Consciousness : 0f;
            return frame;
        }

        private static bool HasZeroHealth(float averageHealth)
        {
            return !float.IsNaN(averageHealth) && !float.IsInfinity(averageHealth) && averageHealth <= DeathHealthThreshold;
        }

        private float ReadLimb(ref SensoryFrame frame, LimbBehaviour limb, PersonConnectomeLimbController? controller, out bool healthValid, out bool connected)
        {
            connected = IsConnectedLimb(limb);
            ReadJoint(ref frame, limb, controller, connected);
            ReadGrip(ref frame, limb, controller);
            healthValid = IsFinite(limb.Health) && IsFinite(limb.InitialHealth) && limb.InitialHealth > 0f;
            // InitialHealth may legitimately be below one on a modified limb.
            // Compare before dividing to avoid overflow for tiny valid baselines.
            var health = GetLimbHealth(limb, healthValid);
            TrackLimbHealth(ref frame, limb, controller, health, healthValid, connected);
            if (!connected)
            {
                var circulation = limb.CirculationBehaviour;
                frame.Disconnected = Mathf.Max(frame.Disconnected, circulation != null &&
                    (circulation.IsDisconnected || !circulation.HasCirculation) ? 1f : 0f);
                // Retain detached liquid readings for diagnostics, but do not
                // let their identities become whole-person control inputs.
                ReadLiquidIdentities(ref frame, limb.CirculationBehaviour, false);
                return health;
            }
            ReadConnectedLimb(ref frame, limb, health, healthValid);
            return health;
        }

        private static void ReadJoint(ref SensoryFrame frame, LimbBehaviour limb, PersonConnectomeLimbController? controller, bool connected)
        {
            var joint = limb.Joint;
            if (!connected || joint == null || joint.transform != limb.transform || joint.connectedBody == null || !IsFinite(joint.jointAngle) || !IsFinite(joint.jointSpeed)) return;
            frame.JointSensingValid = true;
            var position = Unit(Mathf.Abs(joint.jointAngle) / 180f);
            var motion = Unit(Mathf.Abs(joint.jointSpeed) / 180f);
            var load = IsFinite(limb.JointStress) ? Unit(limb.JointStress / 100f) : 0f;
            frame.JointPosition = Mathf.Max(frame.JointPosition, position);
            frame.JointMotion = Mathf.Max(frame.JointMotion, motion);
            if (IsFinite(limb.JointStress)) frame.NeuralJointLoad = Mathf.Max(frame.NeuralJointLoad, load);
            if (controller == null) return;
            // Side-aware copy for the appended proprioceptive afferents. The
            // body-wide maxima above stay unchanged for the original fly
            // channels, so the legacy drive surface is untouched.
            if (controller.NeuralSide == 1)
            {
                frame.JointPositionLeft = Mathf.Max(frame.JointPositionLeft, position);
                frame.JointLoadLeft = Mathf.Max(frame.JointLoadLeft, load);
                frame.SideJointSensingValid = true;
            }
            else if (controller.NeuralSide == 2)
            {
                frame.JointPositionRight = Mathf.Max(frame.JointPositionRight, position);
                frame.JointLoadRight = Mathf.Max(frame.JointLoadRight, load);
                frame.SideJointSensingValid = true;
            }

            // Per-region joint angles for the somatotopic cortex.
            frame.RegionalJointValid = true;
            switch (controller.NeuralRegion)
            {
                case 0:
                    frame.JointAngleHead = Mathf.Max(frame.JointAngleHead, position);
                    break;
                case 1:
                    if (controller.NeuralSide == 1) frame.JointAngleArmsLeft = Mathf.Max(frame.JointAngleArmsLeft, position);
                    else if (controller.NeuralSide == 2) frame.JointAngleArmsRight = Mathf.Max(frame.JointAngleArmsRight, position);
                    break;
                case 2:
                    if (controller.NeuralSide == 1) frame.JointAngleLegsLeft = Mathf.Max(frame.JointAngleLegsLeft, position);
                    else if (controller.NeuralSide == 2) frame.JointAngleLegsRight = Mathf.Max(frame.JointAngleLegsRight, position);
                    break;
                case 3:
                    frame.JointAngleCore = Mathf.Max(frame.JointAngleCore, position);
                    break;
            }
        }

        // Grip pressure sensing: a holding hand is a tactile afferent, not a
        // behavior branch. The brain decides whether the grip stays.
        private static void ReadGrip(ref SensoryFrame frame, LimbBehaviour limb, PersonConnectomeLimbController? controller)
        {
            var grip = limb.GripBehaviour;
            if (grip == null || controller == null) return;
            var holding = grip.isHolding ? 1f : 0f;
            frame.GripValid = true;
            if (controller.NeuralSide == 1) frame.GripLeft = Mathf.Max(frame.GripLeft, holding);
            else if (controller.NeuralSide == 2) frame.GripRight = Mathf.Max(frame.GripRight, holding);
        }

        private static float GetLimbHealth(LimbBehaviour limb, bool healthValid)
        {
            if (!healthValid) return 0f;
            if (limb.Health >= limb.InitialHealth) return 1f;
            return Unit(limb.Health / limb.InitialHealth);
        }

        private void TrackLimbHealth(ref SensoryFrame frame, LimbBehaviour limb, PersonConnectomeLimbController? controller, float health, bool healthValid, bool connected)
        {
            if (healthValid && connected)
            {
                if (healthSamples.TryGetValue(limb, out var previous) && ApproximatelyEqual(previous.InitialHealth, limb.InitialHealth) && health < previous.Health)
                {
                    var damage = previous.Health - health;
                    if (damage > frame.DamageEvent)
                    {
                        frame.DamageEvent = damage;
                        RecordNociceptiveLocation(ref frame, limb, controller);
                    }
                }
                if (health > DeathHealthThreshold) healthSamples[limb] = new LimbHealthSample { Health = health, InitialHealth = limb.InitialHealth };
                else healthSamples.Remove(limb);
                return;
            }
            if (IsLostLimb(limb) && healthSamples.TryGetValue(limb, out var lostPrevious) && ApproximatelyEqual(lostPrevious.InitialHealth, limb.InitialHealth))
            {
                if (lostPrevious.Health > frame.DamageEvent)
                {
                    frame.DamageEvent = lostPrevious.Health;
                    RecordNociceptiveLocation(ref frame, limb, controller);
                }
            }
            healthSamples.Remove(limb);
        }

        // Somatotopic injury location for the appended nociceptive afferents.
        // The original PainRegion/PainBearing routing is deliberately not
        // touched; this is a separate channel with its own convention.
        private static void RecordNociceptiveLocation(ref SensoryFrame frame, LimbBehaviour limb, PersonConnectomeLimbController? controller)
        {
            frame.NociceptiveRegion = controller?.NeuralRegion ?? -1;
            frame.NociceptiveSide = controller?.NeuralSide ?? 0;
        }

        private static bool ApproximatelyEqual(float left, float right)
        {
            return IsFinite(left) && IsFinite(right) && Mathf.Abs(left - right) <= .0001f;
        }

        private void ReadConnectedLimb(ref SensoryFrame frame, LimbBehaviour limb, float health, bool healthValid)
        {
            frame.Breakage = Mathf.Max(frame.Breakage, limb.Broken || limb.CurrentlyShattered != 0 ? 1f : 0f);
            frame.JointStress = Mathf.Max(frame.JointStress, Unit(limb.JointStress / 100f));
            frame.Heat = Mathf.Max(frame.Heat, TemperatureHeat(limb.BodyTemperature));
            frame.Heat = Mathf.Max(frame.Heat, TemperatureHeat(limb.InternalTemperature));
            frame.Cold = Mathf.Max(frame.Cold, TemperatureCold(limb.BodyTemperature));
            frame.Cold = Mathf.Max(frame.Cold, TemperatureCold(limb.InternalTemperature));
            frame.Frozen = Mathf.Max(frame.Frozen, limb.Frozen ? 1f : 0f);
            frame.Paralysis = Mathf.Max(frame.Paralysis, limb.IsParalysed ? 1f : 0f);
            frame.Numbness = Mathf.Max(frame.Numbness, Unit(limb.Numbness));
            if (healthValid)
            {
                // Report the derived minimum health as the vitality proxy.
                frame.Vitality = frame.VitalityValid ? Mathf.Min(frame.Vitality, health) : health;
                frame.VitalityValid = true;
            }
            frame.LungDamage = Mathf.Max(frame.LungDamage, limb.HasLungs && limb.LungsPunctured ? 1f : 0f);
            frame.Touch = Mathf.Max(frame.Touch, limb.IsOnFloor ? 1f : 0f);
            ReadRegionalTouch(ref frame, limb);
            ReadCirculation(ref frame, limb.CirculationBehaviour);
            ReadPhysical(ref frame, limb.PhysicalBehaviour);
            frame.Infection = Mathf.Max(frame.Infection, limb.IsZombie ? 1f : 0f);
        }

        private void ReadRegionalTouch(ref SensoryFrame frame, LimbBehaviour limb)
        {
            var physical = limb.PhysicalBehaviour;
            var contact = limb.IsOnFloor || (physical != null && (physical.IsTouchingSomething || physical.beingHeldByGripper));
            if (!contact) return;
            var name = limb.name ?? String.Empty;
            if (limb.HasBrain || ContainsAny(name, HeadNames)) { frame.TouchHead = 1f; frame.RegionalTouchValid = true; }
            else if (ContainsAny(name, ArmNames)) { frame.TouchArms = 1f; frame.RegionalTouchValid = true; }
            else if (ContainsAny(name, LegNames)) { frame.TouchLegs = 1f; frame.RegionalTouchValid = true; }
            else if (ContainsAny(name, CoreNames)) { frame.TouchCore = 1f; frame.RegionalTouchValid = true; }
        }

        private static bool IsLostLimb(LimbBehaviour limb)
        {
            return limb != null && (limb.IsDismembered || (limb.PhysicalBehaviour != null && limb.PhysicalBehaviour.isDisintegrated));
        }

        private bool IsConnectedLimb(LimbBehaviour limb)
        {
            if (limb == null || IsLostLimb(limb) || root == null ||
                (limb.transform != root.transform && !limb.transform.IsChildOf(root.transform))) return false;
            var circulation = limb.CirculationBehaviour;
            return circulation != null && !circulation.IsDisconnected && circulation.HasCirculation;
        }

        private void ReadCirculation(ref SensoryFrame frame, CirculationBehaviour circulation)
        {
            if (circulation == null)
            {
                invalidLiquidReadings++;
                return;
            }

            frame.Bleeding = Mathf.Max(frame.Bleeding, Unit(circulation.BleedingRate));
            frame.InternalBleeding = Mathf.Max(frame.InternalBleeding, Unit(circulation.InternalBleedingIntensity));
            frame.Heartbeat = Mathf.Max(frame.Heartbeat, Unit(circulation.GetHeartRate() / 120f));
            // HasBloodFlow is an observed native state: false is a known zero even if
            // the optional flow scalar is unavailable. A non-finite positive-flow
            // scalar remains unknown, rather than becoming a fabricated deficit.
            var circulationValueKnown = !circulation.HasBloodFlow || IsFinite(circulation.BloodFlow);
            if (circulationValueKnown)
            {
                var circulationValue = circulation.HasBloodFlow ? Unit(circulation.BloodFlow) : 0f;
                frame.Circulation = frame.CirculationValid ? Mathf.Min(frame.Circulation, circulationValue) : circulationValue;
                frame.CirculationValid = true;
            }
            frame.Disconnected = Mathf.Max(frame.Disconnected, circulation.IsDisconnected || !circulation.HasCirculation ? 1f : 0f);
            frame.Wounds = Mathf.Max(frame.Wounds, Unit((circulation.StabWoundCount + circulation.GunshotWoundCount + circulation.BleedingPointCount) / 8f));
            var bloodDeficit = ReadBloodDeficit(ref frame, circulation, out var bloodValid);
            if (bloodValid)
            {
                frame.Blood = frame.BloodValid ? Mathf.Max(frame.Blood, bloodDeficit) : bloodDeficit;
                frame.BloodValid = true;
            }
            ReadLiquidIdentities(ref frame, circulation, true);
        }

        private float ReadBloodDeficit(ref SensoryFrame frame, CirculationBehaviour circulation, out bool valid)
        {
            frame.BloodExpectedSamples++;
            valid = false;
            if (circulation.LiquidDistribution == null) return 0f;
            // Native GetAmountOfBlood dereferences its original-liquid entry.
            // Malformed containers must remain unavailable rather than throw.
            foreach (var entry in circulation.LiquidDistribution)
            {
                if (entry.Value == null) return 0f;
            }
            var amount = circulation.GetAmountOfBlood();
            if (!IsFinite(amount) || amount < 0f)
            {
                valid = false;
                return 0f;
            }

            frame.NativeBloodMinimum = frame.BloodSampleCount == 0 ? amount : Mathf.Min(frame.NativeBloodMinimum, amount);
            frame.NativeBloodMaximum = frame.BloodSampleCount == 0 ? amount : Mathf.Max(frame.NativeBloodMaximum, amount);
            frame.BloodSampleCount++;
            if (amount == 0f)
            {
                valid = bloodBaselines.ContainsKey(circulation);
                return valid ? 1f : 0f;
            }

            if (!bloodBaselines.TryGetValue(circulation, out var baseline) || amount > baseline)
            {
                bloodBaselines[circulation] = amount;
                valid = true;
                return 0f;
            }

            valid = true;
            return 1f - Unit(amount / baseline);
        }

        private enum LiquidKind
        {
            UnknownExposure, Blood, Hazard, Sedative, Stimulant, Restorative, Painkiller, OtherExposure
        }

        private struct LiquidReading
        {
            public float Fraction;
            public LiquidKind Kind;
        }

        // Exact stock IDs from Global.Awake in the installed 1.27.17 assembly.
        // These are engineered exposure routes, not measurements of an effect.
        private static LiquidKind ClassifyLiquid(string identity)
        {
            switch (identity)
            {
                case "BLOOD": return LiquidKind.Blood;
                case "GORSE BLOOD":
                case "OIL":
                case "NITRO":
                case "TRITIUM":
                case "COOLANT":
                case "REANIMATION AGENT":
                case "ACID":
                case "BONE EATING POISON":
                case "INSTANT DEATH POISON":
                case "FREEZE POISON":
                case "OSTEOMORPHOSIS AGENT":
                case "VESTIBULAR POISON":
                case "MUSCLE POISON":
                case "NUMBING POISON":
                case "EXPLOSION POISON":
                case "CRUSHING POISON":
                case "DISTORTION POISON":
                case "CIRCULATION POISON":
                case "COMBUSTION AGENT":
                case "TISSUE DECONSTRUCTION AGENT": return LiquidKind.Hazard;
                case "KNOCKOUT POISON": return LiquidKind.Sedative;
                case "ADRENALINE": return LiquidKind.Stimulant;
                case "PAIN KILLER": return LiquidKind.Painkiller;
                case "COAGULATION SERUM":
                case "LIFE SERUM":
                case "MENDING SERUM":
                case "IMMORTALITY SERUM":
                case "REGENERATION SERUM": return LiquidKind.Restorative;
                case "ULTRA STRENGTH SERUM":
                case "DURABILITY SERUM":
                case "ENHANCING SERUM":
                case "EXOTIC LIQUID":
                case "INERT LIQUID":
                case "BEVERAGE M04":
                case "WATER BREATHING SERUM":
                case "INERT PINK LIQUID":
                case "MIRRORISING AGENT":
                case "TRANSPARENCY AGENT":
                case "MASS AGENT":
                case "DEBUG LIQUID 001": return LiquidKind.OtherExposure;
                default: return LiquidKind.UnknownExposure;
            }
        }

        private void ReadLiquidIdentities(ref SensoryFrame frame, CirculationBehaviour circulation, bool applyEffects)
        {
            if (circulation == null)
            {
                invalidLiquidReadings++;
                return;
            }

            var total = circulation.TotalLiquidAmount;
            if (circulation.LiquidDistribution == null || !IsFinite(total) || total < 0f)
            {
                invalidLiquidReadings++;
                return;
            }
            readableLiquidContainers++;
            foreach (var entry in circulation.LiquidDistribution)
            {
                ProcessLiquidEntry(ref frame, entry.Key, entry.Value == null ? (float?)null : entry.Value.Raw, total, applyEffects);
            }
        }

        private void ProcessLiquidEntry(ref SensoryFrame frame, Liquid entry, float? rawAmount, float total, bool applyEffects)
        {
            if (entry == null || !rawAmount.HasValue || !IsFinite(rawAmount.Value) || rawAmount.Value < 0f)
            {
                invalidLiquidReadings++;
                return;
            }
            if (rawAmount.Value == 0f) return;
            if (total <= 0f || !LiquidAndStatusReader.TryNormalizeFraction(rawAmount.Value, total, out var fraction))
            {
                invalidLiquidReadings++;
                return;
            }
            var identity = Liquid.GetIdentity(entry);
            var kind = ClassifyLiquid(identity);
            var name = !String.IsNullOrEmpty(identity) ? identity : (entry.GetDisplayName() ?? "Unnamed liquid") + " (unregistered)";
            if (!liquidReadings.TryGetValue(name, out var reading) || fraction > reading.Fraction)
                liquidReadings[name] = new LiquidReading { Fraction = fraction, Kind = kind };
            if (applyEffects) ApplyLiquidEffect(ref frame, kind, fraction);
        }

        private static void ApplyLiquidEffect(ref SensoryFrame frame, LiquidKind kind, float amount)
        {
            if (kind != LiquidKind.Blood) frame.LiquidExposure = Mathf.Max(frame.LiquidExposure, amount);
            switch (kind)
            {
                case LiquidKind.Hazard: frame.LiquidHazard = Mathf.Max(frame.LiquidHazard, amount); break;
                case LiquidKind.Sedative: frame.LiquidSedation = Mathf.Max(frame.LiquidSedation, amount); break;
                case LiquidKind.Stimulant: frame.LiquidStimulation = Mathf.Max(frame.LiquidStimulation, amount); break;
                case LiquidKind.Restorative: frame.LiquidHealing = Mathf.Max(frame.LiquidHealing, amount); break;
                case LiquidKind.Painkiller: frame.LiquidPainkiller = Mathf.Max(frame.LiquidPainkiller, amount); break;
                case LiquidKind.OtherExposure: frame.LiquidOther = Mathf.Max(frame.LiquidOther, amount); break;
            }
        }

        // Vertical water geometry measured at the head. People Playground
        // publishes the current water surface level on every physical object;
        // depth is how far the head sits below that line, normalized to a body
        // length. WaterSurface is the opposite state (body wet, head clear, no
        // floor contact), which is what a floating person feels. Both are raw
        // measurements: the connectome decides what to do with them.
        private void ReadWaterDepth(ref SensoryFrame frame)
        {
            frame.WaterDepth = 0f;
            frame.WaterSurface = 0f;
            frame.WaterDepthValid = false;
            var anchor = FindStatusAnchor();
            var physical = anchor != null ? anchor.GetComponent<PhysicalBehaviour>() : null;
            if (physical == null) return;
            var wet = physical.IsUnderWater || (IsFinite(physical.Wetness) && physical.Wetness > .05f);
            if (!wet || !IsFinite(physical.CurrentWaterSurfaceLevel)) return;
            frame.WaterDepthValid = true;
            var depth = physical.CurrentWaterSurfaceLevel - anchor.position.y;
            frame.WaterDepth = depth > 0f ? Unit(depth / WaterDepthNormalizer) : 0f;
            frame.WaterSurface = depth <= 0f && !person.IsTouchingFloor && frame.UnderWater > .5f ? 1f : 0f;
        }

        private static void ReadPhysical(ref SensoryFrame frame, PhysicalBehaviour physical)
        {
            if (physical == null)
            {
                return;
            }

            frame.Fire = Mathf.Max(frame.Fire, GetFireValue(physical));
            frame.Heat = Mathf.Max(frame.Heat, TemperatureHeat(physical.Temperature));
            frame.Cold = Mathf.Max(frame.Cold, TemperatureCold(physical.Temperature));
            frame.BurnProgress = Mathf.Max(frame.BurnProgress, Unit(physical.BurnProgress));
            frame.Wetness = Mathf.Max(frame.Wetness, Unit(physical.Wetness));
            frame.Charge = Mathf.Max(frame.Charge, Unit(Mathf.Abs(physical.Charge)));
            frame.UnderWater = Mathf.Max(frame.UnderWater, physical.IsUnderWater ? 1f : 0f);
            frame.Wetness = Mathf.Max(frame.Wetness, frame.UnderWater);
            frame.Lava = Mathf.Max(frame.Lava, physical.IsInLava ? 1f : 0f);
            frame.Stabbed = Mathf.Max(frame.Stabbed, physical.IsBeingStabbed ? 1f : 0f);
            frame.PhysicalContact = Mathf.Max(frame.PhysicalContact, physical.IsTouchingSomething || physical.beingHeldByGripper ? 1f : 0f);
            frame.Weightless = Mathf.Max(frame.Weightless, physical.IsWeightless ? 1f : 0f);
            frame.Sliding = Mathf.Max(frame.Sliding, physical.isSliding ? 1f : 0f);
        }

        private static float GetFireValue(PhysicalBehaviour physical)
        {
            return physical.OnFire ? Unit(physical.BurnIntensity) : 0f;
        }

        private static float TemperatureHeat(float temperature)
        {
            return Unit((temperature - 39f) / 61f);
        }

        private static float TemperatureCold(float temperature)
        {
            return Unit((32f - temperature) / 32f);
        }

        private static float AmbientTemperatureHeat(float temperature)
        {
            return Unit((temperature - 30f) / 70f);
        }

        private static float AmbientTemperatureCold(float temperature)
        {
            return Unit((10f - temperature) / 10f);
        }

        private void ApplyCollision(ref SensoryFrame frame)
        {
            frame.Touch = Mathf.Max(frame.Touch, collision);
            frame.Impact = Mathf.Max(frame.Impact, collision);
            frame.Vibration = Mathf.Max(Mathf.Max(vibration, frame.Impact * .6f), Mathf.Max(frame.PhysicalContact * .2f, frame.Sliding * .25f));
            frame.Projectile = projectile;
            collision *= .65f;
            vibration *= .82f;
            projectile *= .35f;
        }

        private void ApplyWalking(float walk)
        {
            appliedWalk = IsFinite(walk) ? Mathf.Clamp(walk, -1f, 1f) : 0f;
            person?.DesiredWalkingDirection = appliedWalk;
        }

        private static float ResolveWalkingRequest(PersonMotorCommand command, float walkingRequestGain)
        {
            if (!IsFinite(command.Walk) || !IsFinite(walkingRequestGain)) return 0f;
            var walkGain = Mathf.Clamp(walkingRequestGain, 0f, 4f);
            if (walkGain <= 0f || Mathf.Abs(command.Walk) <= .001f) return 0f;

            var magnitude = Mathf.Clamp01(Mathf.Abs(command.Walk) * walkGain);
            if (!IsFinite(magnitude) || magnitude <= .001f) return 0f;
            var sign = command.Walk < 0f ? -1f : 1f;
            // The native gait only engages above its own gate. The retained
            // offset is that gate; the slope above it is the neural request,
            // so walking vigor is monotonic instead of pinned to a constant
            // minimum speed.
            return Mathf.Clamp(sign * (NativeWalkingGate + magnitude * (1f - NativeWalkingGate)), -1f, 1f);
        }

        private static float ElapsedSeconds(float value)
        {
            return IsFinite(value) && value > 0f ? Mathf.Clamp(value, 0f, 1f) : .05f;
        }

        internal bool IsOwnTransform(Transform candidate)
        {
            if (candidate == null || root == null)
            {
                return false;
            }

            if (candidate == root.transform || candidate.IsChildOf(root.transform)) return true;
            for (var i = 0; i < limbs.Count; i++)
            {
                var limb = limbs[i];
                if (limb != null && (candidate == limb.transform || candidate.IsChildOf(limb.transform))) return true;
            }

            return false;
        }

        private void ReadNearby(ref SensoryFrame f, ref string audioSourceSummary)
        {
            lightOwners.Clear();
            sampledOwners.Clear();
            sampledLightSprites.Clear();
            sampledAudioSources.Clear();
            var head = FindStatusAnchor();
            var origin = (Vector2)head.position;
            var facing = InitializeNearbyState(ref f, head, out var headCollider);
            sensorOrigin = origin;
            sensorFacing = facing;
            sensorFacingValid = f.GazeValid;
            sensorBlinkCandidate = false;
            sensorBlinkStrength = 0f;
            PruneComponentDiscoveryCache(MaxComponentDiscoveryRemovalsPerSample);
            EnqueueExpiredComponentDiscoveries();
            RefreshQueuedComponentDiscoveries(MaxComponentDiscoveryRefreshesPerSample);
            nearbyScanState.Reset(origin, facing, headCollider);
            nearbyScanState.FacingValid = f.GazeValid;
            var scanState = nearbyScanState;
            Array.Clear(visualCandidates, 0, visualCandidates.Length);
            ReadAmbientTemperature(ref f, origin);
            var hitCount = Physics2D.OverlapCircleNonAlloc(origin, visionRadius, nearbyColliders);
            f.LocalLightLimited = hitCount == nearbyColliders.Length;
            f.VisionLimited = hitCount == nearbyColliders.Length;
            f.SoundLimited = hitCount == nearbyColliders.Length;
            for (var i = 0; i < hitCount; i++)
            {
                ProcessNearbyCollider(ref f, nearbyColliders[i], scanState);
            }

            // A blinking fuse is a light edge, not a new sensor population.
            // Emit one ON/OFF sample on the transition so the existing
            // light-change populations see the blink without a new neuron.
            if (!hasSensorBlink)
            {
                sensorBlinkOn = sensorBlinkCandidate;
                hasSensorBlink = true;
            }
            else
            {
                if (sensorBlinkCandidate && !sensorBlinkOn) f.ExplosiveBlinkOn = sensorBlinkStrength;
                else if (!sensorBlinkCandidate && sensorBlinkOn) f.ExplosiveBlinkOff = sensorBlinkStrength;
                sensorBlinkOn = sensorBlinkCandidate;
            }

            f.Light = Unit(f.AmbientLight + f.LocalLight);
            f.VisualFieldValid = f.GazeValid;
            audioSourceSummary = scanState.AudioSourceSummary;
            ReadVisualCandidates(ref f, origin, facing, head, scanState.CandidateCount);
            ReadCliff(ref f, origin, facing);
            ReadInescapable(ref f, origin);
        }

        // P3 inescapable sensor: count passable escape routes with a short
        // raycast fan and require both legs pinned. A collapse may only be
        // decoded from this, never from a bare threat.
        private const int EscapeRouteRays = 8;
        private const float EscapeRouteRayDistance = 2.5f;
        private void ReadInescapable(ref SensoryFrame frame, Vector2 origin)
        {
            // Only raycast while actually threatened: the inescapable sensor is
            // what licenses a collapse, and it must not burn raycasts at idle.
            frame.EscapeRoutes = 0;
            var threatened = frame.Pain > .3f || frame.SubmergedHypoxia > .3f || frame.Fire > .3f || frame.LiquidHazard > .3f;
            if (!threatened) return;
            var passable = 0;
            for (var i = 0; i < EscapeRouteRays; i++)
            {
                var angle = i * (360f / EscapeRouteRays) * .0174533f;
                var direction = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle));
                var target = new Vector2(origin.x + direction.x * EscapeRouteRayDistance, origin.y + direction.y * EscapeRouteRayDistance);
                var blocked = false;
                var hitCount = Physics2D.LinecastNonAlloc(origin, target, blastLinecastHits);
                if (hitCount == blastLinecastHits.Length) { blocked = true; }
                else
                {
                    for (var j = 0; j < hitCount; j++)
                    {
                        var hit = blastLinecastHits[j].collider;
                        if (hit == null || IsOwnTransform(hit.transform)) continue;
                        blocked = true;
                        break;
                    }
                }
                if (!blocked) passable++;
            }

            frame.EscapeRoutes = passable;
            var legsPinned = CountPinnedLegs() >= 2;
            frame.Inescapable = legsPinned && passable <= 1;
        }

        private int CountPinnedLegs()
        {
            var pinned = 0;
            foreach (var limb in limbs)
            {
                if (limb == null) continue;
                if (!IsLeg(limb.name)) continue;
                if (limb.IsOnFloor || limb.PhysicalBehaviour?.IsTouchingSomething == true) pinned++;
            }
            return pinned;
        }

        private static bool IsLeg(string limbName)
        {
            if (string.IsNullOrEmpty(limbName)) return false;
            foreach (var name in LegNames)
            {
                if (limbName.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private ComponentDiscovery GetComponentDiscovery(PhysicalBehaviour owner)
        {
            if (componentCache.TryGetValue(owner, out var observed)) observed.LastObservedTime = Time.time;
            var firstOwnerThisSample = sampledOwners.Add(owner);
            if (!firstOwnerThisSample && componentCache.TryGetValue(owner, out var repeatedCached)) return repeatedCached;
            componentCache.TryGetValue(owner, out var cached);
            owner.GetComponents(componentBuffer);
            var directHintsChanged = cached == null || cached.ChildCount != owner.transform.childCount || cached.ComponentCount != componentBuffer.Count;
            var age = cached == null ? float.MaxValue : Time.time - cached.LastRefreshTime;
            var expired = directHintsChanged || !IsFinite(age) || age < 0f || age >= ComponentDiscoveryMaxAgeSeconds;
            if (cached != null)
            {
                if (directHintsChanged)
                {
                    cached.TopologyDirty = true;
                    if (currentDiscoveryRefreshBudget > 0)
                    {
                        currentDiscoveryRefreshBudget--;
                        return BuildComponentDiscovery(owner, cached);
                    }
                    QueueDiscoveryRefresh(owner);
                }
                else if (expired)
                {
                    QueueDiscoveryRefresh(owner);
                }
                return cached;
            }

            return BuildComponentDiscovery(owner, null);
        }

        private ComponentDiscovery BuildComponentDiscovery(PhysicalBehaviour owner, ComponentDiscovery? cached)
        {
            FindThreatComponents(componentBuffer, out var threatFirearm, out var threatExplosive, out var threatSpike, out var threatSticky);
            var discovery = new ComponentDiscovery
            {
                ChildCount = owner.transform.childCount,
                ComponentCount = componentBuffer.Count,
                LastRefreshTime = Time.time,
                LastObservedTime = cached?.LastObservedTime ?? Time.time,
                TopologyDirty = false,
                Glowtube = owner.GetComponent<GlowtubeBehaviour>(),
                Bulb = owner.GetComponent<BulbBehaviour>(),
                Led = owner.GetComponent<LEDBulbBehaviour>(),
                Toggle = owner.GetComponent<ActivationToggleBehaviour>(),
                Floodlight = owner.GetComponent<SingleFloodlightBehaviour>(),
                Jukebox = owner.GetComponent<JukeboxBehaviour>(),
                Identity = owner.GetComponentInParent<SerialiseInstructions>(),
                // Root components are already in componentBuffer from the
                // bounded discovery pass, so threat detection costs no extra
                // hierarchy scan. A firearm/explosive is normally on the root
                // PhysicalBehaviour of the item. One pass finds all four.
                Firearm = threatFirearm,
                Explosive = threatExplosive,
                Spike = threatSpike,
                Sticky = threatSticky
            };
            SubscribeExplosive(discovery, cached);
            owner.gameObject.GetComponentsInChildren(true, nativeLightSprites);
            discovery.NativeLightSprites = CopyToArray(nativeLightSprites, cached?.NativeLightSprites);
            owner.gameObject.GetComponentsInChildren(true, flashlightAttachments);
            discovery.FlashlightAttachments = CopyToArray(flashlightAttachments, cached?.FlashlightAttachments);
            owner.gameObject.GetComponentsInChildren(true, nearbyAudioSources);
            discovery.AudioSources = CopyToArray(nearbyAudioSources, cached?.AudioSources);
            groupSpriteBuffer.Clear();
            if (discovery.Toggle?.LightObject != null)
            {
                discovery.Toggle.LightObject.GetComponentsInChildren(true, lightSpriteBuffer);
                groupSpriteBuffer.AddRange(lightSpriteBuffer);
            }
            if (discovery.Floodlight?.ToToggle != null)
            {
                discovery.Floodlight.ToToggle.GetComponentsInChildren(true, lightSpriteBuffer);
                groupSpriteBuffer.AddRange(lightSpriteBuffer);
            }
            discovery.GroupLightSprites = CopyToArray(groupSpriteBuffer, cached?.GroupLightSprites);
            componentCache[owner] = discovery;
            if (cached == null) componentCacheOwners.Add(owner);
            return discovery;
        }

        private static void FindThreatComponents(List<Component> components, out FirearmBehaviour? firearm, out ExplosiveBehaviour? explosive, out SpikeGrenadeBehaviour? spike, out StickyGrenadeBehaviour? sticky)
        {
            firearm = null;
            explosive = null;
            spike = null;
            sticky = null;
            for (var i = 0; i < components.Count; i++)
            {
                var component = components[i];
                if (component is FirearmBehaviour f) firearm = f;
                else if (component is ExplosiveBehaviour e) explosive = e;
                else if (component is SpikeGrenadeBehaviour s) spike = s;
                else if (component is StickyGrenadeBehaviour t) sticky = t;
            }
        }

        private void SubscribeExplosive(ComponentDiscovery discovery, ComponentDiscovery? cached)
        {
            // Periodic discovery refreshes must not stack listeners.
            if (cached != null && ReferenceEquals(cached.Explosive, discovery.Explosive))
            {
                discovery.ExplodeHandler = cached.ExplodeHandler;
                return;
            }

            if (cached != null) UnsubscribeExplosive(cached);
            var explosive = discovery.Explosive;
            if (explosive == null) return;
            discovery.ExplodeHandler = () => HandleExplosion(explosive);
            explosive.OnExplode.AddListener(discovery.ExplodeHandler);
        }

        private static void UnsubscribeExplosive(ComponentDiscovery discovery)
        {
            if (discovery.Explosive != null && discovery.ExplodeHandler != null)
            {
                discovery.Explosive.OnExplode.RemoveListener(discovery.ExplodeHandler);
            }

            discovery.ExplodeHandler = null;
        }

        private static T[] CopyToArray<T>(List<T> source, T[]? destination)
        {
            destination = destination == null || destination.Length != source.Count ? new T[source.Count] : destination;
            source.CopyTo(destination);
            return destination;
        }

        private void QueueDiscoveryRefresh(PhysicalBehaviour owner)
        {
            // FIFO ordering keeps a stable collider order from starving later owners.
            if (queuedDiscoveryOwners.Add(owner)) discoveryRefreshQueue.Enqueue(owner);
        }

        private void EnqueueExpiredComponentDiscoveries()
        {
            var now = Time.time;
            var checks = Math.Min(MaxComponentDiscoveryExpiryChecksPerSample, componentCacheOwners.Count);
            for (var i = 0; i < checks; i++)
            {
                if (componentDiscoveryExpiryCursor >= componentCacheOwners.Count) componentDiscoveryExpiryCursor = 0;
                var owner = componentCacheOwners[componentDiscoveryExpiryCursor++];
                if (owner == null || !componentCache.TryGetValue(owner, out var cached)) continue;
                var observedAge = now - cached.LastObservedTime;
                if (!IsFinite(observedAge) || observedAge >= ComponentDiscoveryEvictionAgeSeconds) continue;
                var age = now - cached.LastRefreshTime;
                if (!IsFinite(age) || age < 0f || age >= ComponentDiscoveryMaxAgeSeconds) QueueDiscoveryRefresh(owner);
            }
        }

        private void RefreshQueuedComponentDiscoveries(int budget)
        {
            var inspected = 0;
            currentDiscoveryRefreshBudget = budget;
            while (inspected < budget && discoveryRefreshQueue.Count > 0)
            {
                inspected++;
                var owner = discoveryRefreshQueue.Dequeue();
                queuedDiscoveryOwners.Remove(owner);
                if (owner == null || !componentCache.TryGetValue(owner, out var cached)) continue;

                var age = Time.time - cached.LastRefreshTime;
                var relevant = Time.time - cached.LastObservedTime;
                if (!IsFinite(relevant) || relevant >= ComponentDiscoveryEvictionAgeSeconds) continue;
                if (!cached.TopologyDirty && IsFinite(age) && age >= 0f && age < ComponentDiscoveryMaxAgeSeconds) continue;
                owner.GetComponents(componentBuffer);
                BuildComponentDiscovery(owner, cached);
            }
            currentDiscoveryRefreshBudget = Math.Max(0, budget - inspected);
        }

        private void PruneComponentDiscoveryCache(int budget)
        {
            var inspected = 0;
            while (inspected < budget && componentCacheOwners.Count > 0)
            {
                inspected++;
                if (componentCacheSweepIndex >= componentCacheOwners.Count) componentCacheSweepIndex = 0;
                var owner = componentCacheOwners[componentCacheSweepIndex];
                if (owner == null)
                {
                    RemoveCachedOwner(owner);
                    RemoveQueuedOwner(owner);
                    RemoveCachedOwnerAt(componentCacheSweepIndex);
                    continue;
                }
                if (!componentCache.ContainsKey(owner))
                {
                    RemoveCachedOwnerAt(componentCacheSweepIndex);
                    continue;
                }

                var observedAge = Time.time - componentCache[owner].LastObservedTime;
                if (!IsFinite(observedAge) || observedAge >= ComponentDiscoveryEvictionAgeSeconds)
                {
                    RemoveCachedOwner(owner);
                    RemoveQueuedOwner(owner);
                    RemoveCachedOwnerAt(componentCacheSweepIndex);
                    continue;
                }

                componentCacheSweepIndex++;
            }
        }

        private void RemoveCachedOwnerAt(int index)
        {
            var last = componentCacheOwners.Count - 1;
            if (index != last) componentCacheOwners[index] = componentCacheOwners[last];
            componentCacheOwners.RemoveAt(last);
            if (componentCacheSweepIndex >= componentCacheOwners.Count) componentCacheSweepIndex = 0;
        }

        private void RemoveCachedOwner(object? owner)
        {
            if (owner is not PhysicalBehaviour physical) return;
            if (componentCache.TryGetValue(physical, out var discovery)) UnsubscribeExplosive(discovery);
            componentCache.Remove(physical);
        }

        private void RemoveQueuedOwner(object? owner)
        {
            if (owner is PhysicalBehaviour physical) queuedDiscoveryOwners.Remove(physical);
        }

        private void ResetComponentDiscoveryCache()
        {
            foreach (var discovery in componentCache.Values) UnsubscribeExplosive(discovery);
            componentCache.Clear();
            componentCacheOwners.Clear();
            discoveryRefreshQueue.Clear();
            queuedDiscoveryOwners.Clear();
            sampledOwners.Clear();
            componentBuffer.Clear();
            groupSpriteBuffer.Clear();
            componentCacheSweepIndex = 0;
            componentDiscoveryExpiryCursor = 0;
            currentDiscoveryRefreshBudget = 0;
        }

        private sealed class NearbyScanState
        {
            public Vector2 Origin;
            public Vector3 Facing;
            public bool FacingValid;
            public Collider2D? HeadCollider;
            public float Closest = float.MaxValue;
            public int CandidateCount;
            public string AudioSourceSummary = "none";

            public void Reset(Vector2 origin, Vector3 facing, Collider2D? headCollider)
            {
                Origin = origin;
                Facing = facing;
                FacingValid = false;
                HeadCollider = headCollider;
                Closest = float.MaxValue;
                CandidateCount = 0;
                AudioSourceSummary = "none";
            }
        }

        private sealed class ComponentDiscovery
        {
            public int ChildCount;
            public int ComponentCount;
            public float LastRefreshTime;
            public float LastObservedTime;
            public bool TopologyDirty;
            public LightSprite[] NativeLightSprites = [];
            public FlashlightAttachmentBehaviour[] FlashlightAttachments = [];
            public SpriteRenderer[] GroupLightSprites = [];
            public AudioSource[] AudioSources = [];
            public GlowtubeBehaviour? Glowtube;
            public BulbBehaviour? Bulb;
            public LEDBulbBehaviour? Led;
            public ActivationToggleBehaviour? Toggle;
            public SingleFloodlightBehaviour? Floodlight;
            public JukeboxBehaviour? Jukebox;
            public SerialiseInstructions? Identity;
            public FirearmBehaviour? Firearm;
            public ExplosiveBehaviour? Explosive;
            public SpikeGrenadeBehaviour? Spike;
            public StickyGrenadeBehaviour? Sticky;
            public UnityAction? ExplodeHandler;
        }

        private void ReadVisualCandidates(ref SensoryFrame frame, Vector2 origin, Vector3 facing, Transform head, int candidateCount)
        {
            Collider2D? closestCollider = null;
            var anchorBody = head?.GetComponent<Rigidbody2D>();
            for (var i = 0; i < candidateCount; i++)
            {
                var point = visualPoints[i];
                var delta = point - origin;
                var bearing = (float)Math.Atan2(facing.x * delta.y - facing.y * delta.x, facing.x * delta.x + facing.y * delta.y) * 57.29578f;
                var band = GetVisualBand(bearing);
                if (frame.ViewAt(band).Observed || !HasExternalLineOfSight(origin, point, visualCandidates[i], ref frame)) continue;
                var collider = visualCandidates[i];
                var physical = collider.GetComponentInParent<PhysicalBehaviour>();
                var targetBody = physical?.rigidbody;
                var strength = frame.LightValid ? Mathf.Clamp01((1f - visualDistances[i] / visionRadius) * frame.Light) : 0f;
                var observation = BuildVisualObservation(collider, new VisualObservationInput(origin, delta, visualDistances[i], bearing, strength, targetBody, anchorBody));
                frame.SetView(band, observation);
                if (closestCollider == null)
                {
                    closestCollider = collider;
                    frame.Vision = strength;
                    frame.VisionHeadBearingDegrees = bearing;
                    frame.VisionHeadBearingValid = true;
                    frame.VisionDirection = WorldHorizontalBearing(delta, out var validDirection);
                    frame.VisionDirectionValid = validDirection;
                    visionTargetSummary = ClassifyVisualTarget(physical, collider);
                    frame.VisualApproach = observation.Approach;
                    frame.VisualGeometryValid = observation.GeometryValid;
                    frame.VisualAngularSize = observation.AngularSize;
                    frame.VisualExpansion = observation.Expansion;
                    frame.VisualAngularSpeed = observation.AngularSpeed;
                }

                // Classified cues for the human cortex: the strongest person,
                // object and projectile in view each get their own sensory
                // channel. Classification is a sensor encoder; the meaning is
                // learned from what follows.
                var classification = ClassifyVisualTarget(physical, collider);
                if (classification == "person" && (!frame.PersonCueValid || strength > frame.PersonCue))
                {
                    frame.PersonCueValid = true;
                    frame.PersonCue = strength;
                    frame.PersonBearingDegrees = bearing;
                    frame.PersonApproach = observation.Approach;
                }
                else if (classification == "object" && (!frame.ObjectCueValid || strength > frame.ObjectCue))
                {
                    frame.ObjectCueValid = true;
                    frame.ObjectCue = strength;
                    frame.ObjectBearingDegrees = bearing;
                    frame.ObjectDistance = visualDistances[i];
                }

                if (PersonConnectomeProjectileDetection.IsMovingProjectile(collider, physical))
                {
                    frame.Projectile = Mathf.Max(frame.Projectile, strength);
                    var projectileStrength = Unit(Mathf.Clamp01(strength * (1f + observation.Approach)));
                    if (!frame.ProjectileCueValid || projectileStrength > frame.ProjectileApproach)
                    {
                        frame.ProjectileCueValid = true;
                        frame.ProjectileBearingDegrees = bearing;
                        frame.ProjectileApproach = projectileStrength;
                    }
                }
            }
        }

        private readonly struct VisualObservationInput
        {
            public readonly Vector2 Origin, Delta;
            public readonly float Distance, Bearing, Strength;
            public readonly Rigidbody2D? TargetBody, AnchorBody;

            public VisualObservationInput(Vector2 origin, Vector2 delta, float distance, float bearing, float strength, Rigidbody2D? targetBody, Rigidbody2D? anchorBody)
            {
                Origin = origin;
                Delta = delta;
                Distance = distance;
                Bearing = bearing;
                Strength = strength;
                TargetBody = targetBody;
                AnchorBody = anchorBody;
            }
        }

        private static VisualObservation BuildVisualObservation(Collider2D collider, VisualObservationInput input)
        {
            var observation = new VisualObservation { Observed = input.Strength > 0f, Strength = input.Strength, BearingDegrees = input.Bearing };
            if (input.Strength <= 0f || input.TargetBody == null || input.AnchorBody == null || !IsFinite(input.TargetBody.velocity.x) || !IsFinite(input.TargetBody.velocity.y) || !IsFinite(input.AnchorBody.velocity.x) || !IsFinite(input.AnchorBody.velocity.y)) return observation;
            var closing = -((input.TargetBody.velocity.x - input.AnchorBody.velocity.x) * input.Delta.x + (input.TargetBody.velocity.y - input.AnchorBody.velocity.y) * input.Delta.y) / input.Distance;
            observation.Approach = Unit(closing / 10f) * input.Strength;
            ReadVisualGeometry(ref observation, collider, input.Origin, input.TargetBody, input.AnchorBody);
            return observation;
        }

        // Cliff sensing: probe the ground a step ahead of the body. A missing
        // floor below the probe point means an edge; near = within arm's reach,
        // far = within a step. The bearing is head-relative so the cortex can
        // steer away. Only runs when the body itself is on ground.
        private const float CliffNearProbe = 1.2f;
        private const float CliffFarProbe = 2.6f;
        private const float CliffDropProbe = 4f;
        private void ReadCliff(ref SensoryFrame frame, Vector2 origin, Vector3 facing)
        {
            frame.CliffCueValid = false;
            frame.CliffCue = 0f;
            frame.CliffNear = 0f;
            if (!sensorFacingValid || !GroundBelow(origin)) return;
            var forward = new Vector2(facing.x, facing.y);
            foreach (var probe in new[] { (Distance: CliffFarProbe, Near: false), (Distance: CliffNearProbe, Near: true) })
            {
                for (var i = 0; i < 3; i++)
                {
                    var angle = -30f + i * 30f;
                    var radians = angle * .0174533f;
                    var rotatedX = forward.x * (float)Math.Cos(radians) - forward.y * (float)Math.Sin(radians);
                    var rotatedY = forward.x * (float)Math.Sin(radians) + forward.y * (float)Math.Cos(radians);
                    var point = new Vector2(origin.x + rotatedX * probe.Distance, origin.y + rotatedY * probe.Distance);
                    if (GroundBelow(point)) continue;
                    frame.CliffCueValid = true;
                    frame.CliffCue = 1f;
                    if (probe.Near) frame.CliffNear = 1f;
                    frame.CliffBearingDegrees = angle;
                    frame.CliffDistance = probe.Distance;
                    return;
                }
            }
        }

        private bool GroundBelow(Vector2 point)
        {
            var hitCount = Physics2D.LinecastNonAlloc(point, new Vector2(point.x, point.y - CliffDropProbe), visionLinecastHits);
            if (hitCount == visionLinecastHits.Length) return false;
            for (var i = 0; i < hitCount; i++)
            {
                var hit = visionLinecastHits[i].collider;
                if (hit == null || IsOwnTransform(hit.transform)) continue;
                return true;
            }

            return false;
        }

        private void ProcessNearbyCollider(ref SensoryFrame frame, Collider2D hit, NearbyScanState state)
        {
            if (hit == null || IsOwnTransform(hit.transform)) return;
            var delta = hit.ClosestPoint(state.Origin) - state.Origin;
            var distance = delta.magnitude;
            if (!IsFinite(distance) || !IsFinite(delta.x)) return;
            ReadNearbyHazards(ref frame, hit, distance);
            var physical = hit.GetComponentInParent<PhysicalBehaviour>();
            if (physical == null) return;
            var discovery = GetComponentDiscovery(physical);
            ReadThreatCue(ref frame, hit, discovery, state, delta, distance);
            ReadFoodCue(ref frame, hit, physical, distance, state.HeadCollider, discovery);
            if (lightOwners.Add(physical))
            {
                ReadLocalLights(ref frame, state.Origin, discovery);
                ReadExternalSound(ref frame, physical, state.Origin, ref state.AudioSourceSummary, discovery);
            }
            ReadExternalTemperature(ref frame, physical, distance);
            if (distance < state.Closest)
            {
                state.Closest = distance;
                frame.Nearby = Mathf.Clamp01(1f - distance / visionRadius);
                frame.NearbyDirection = Mathf.Abs(delta.x) < .001f ? 0f : Mathf.Sign(delta.x);
            }
            AddVisualCandidate(ref frame, hit, state, delta, distance);
        }

        private void ReadNearbyHazards(ref SensoryFrame frame, Collider2D hit, float distance)
        {
            var acidPool = hit.GetComponentInParent<AcidPoolBehaviour>();
            if (acidPool != null && !IsOwnTransform(acidPool.transform) && distance <= .05f)
                frame.AcidExposure = Mathf.Max(frame.AcidExposure, Mathf.Max(Unit(acidPool.AcidProgress), Unit(acidPool.PainIntensity)));
            var lava = hit.GetComponentInParent<LavaBehaviour>();
            if (lava == null || IsOwnTransform(lava.transform)) return;
            var distanceSignal = Mathf.Clamp01(1f - distance / visionRadius);
            frame.Lava = Mathf.Max(frame.Lava, distanceSignal);
            frame.AmbientHeat = Mathf.Max(frame.AmbientHeat, AmbientTemperatureHeat(lava.LavaTemperature) * distanceSignal);
        }

        private void ReadThreatCue(ref SensoryFrame frame, Collider2D hit, ComponentDiscovery discovery, NearbyScanState state, Vector2 delta, float distance)
        {
            var firearm = discovery.Firearm;
            var explosive = discovery.Explosive;
            var spike = discovery.Spike;
            var sticky = discovery.Sticky;
            if (firearm == null && explosive == null && spike == null && sticky == null) return;
            if (!state.FacingValid || distance <= .001f || distance > visionRadius) return;
            if (state.Facing.x * delta.x + state.Facing.y * delta.y <= 0f) return;
            if (!HasExternalLineOfSight(state.Origin, hit.ClosestPoint(state.Origin), hit, ref frame)) return;

            var proximity = Unit(1f - distance / visionRadius);
            var bearing = HeadBearing(delta, state.Facing);
            if (firearm != null)
            {
                var aim = ComputeWeaponAim(firearm, state.Origin);
                var cue = proximity * (.25f + .75f * aim);
                if (cue > frame.WeaponCue)
                {
                    frame.WeaponCueValid = true;
                    frame.WeaponCue = cue;
                    frame.WeaponBearingDegrees = bearing;
                    frame.WeaponAim = aim;
                }
            }

            // Presence of an explosive is a weak cue; an armed/ignited fuse is
            // strong. The sensor reports the fuse state, the brain learns what
            // the state predicts.
            var armed = explosive != null && explosive.Armed;
            var ignited = spike != null && spike.Ignited;
            var stickyArmed = sticky != null && sticky.Explosive != null && sticky.Explosive.Armed;
            var fuse = armed || ignited || stickyArmed ? 1f : .2f;
            var explosiveCue = proximity * (.15f + .85f * fuse);
            if (explosiveCue > frame.ExplosiveCue)
            {
                frame.ExplosiveCueValid = true;
                frame.ExplosiveCue = explosiveCue;
                frame.ExplosiveBearingDegrees = bearing;
                frame.ExplosiveFuse = fuse;
            }

            // The fuse lamp is a real observable light. Read its enabled state
            // instead of synthesizing a blink from the fuse timer.
            SpriteRenderer? fuseLight = null;
            if (spike != null && spike.Light != null) fuseLight = spike.Light;
            else if (sticky != null && sticky.light != null) fuseLight = sticky.light;
            if (fuseLight != null && fuse > .5f)
            {
                // Strength is tracked on both edges so the OFF transition still
                // carries how close the fuse was, not just zero.
                sensorBlinkStrength = Mathf.Max(sensorBlinkStrength, proximity);
                var color = fuseLight.color;
                sensorBlinkCandidate = fuseLight.enabled && IsFinite(color.a) && color.a > .2f;
            }
        }

        private static float ComputeWeaponAim(FirearmBehaviour firearm, Vector2 head)
        {
            var barrel = firearm.BarrelPosition;
            var direction = firearm.BarrelDirection;
            var dx = head.x - barrel.x;
            var dy = head.y - barrel.y;
            var targetLength = (float)Math.Sqrt(dx * dx + dy * dy);
            var directionLength = (float)Math.Sqrt(direction.x * direction.x + direction.y * direction.y);
            if (!IsFinite(targetLength) || !IsFinite(directionLength) || targetLength <= .05f || directionLength <= .001f) return 0f;
            var cosine = (direction.x * dx + direction.y * dy) / (directionLength * targetLength);
            if (!IsFinite(cosine)) return 0f;
            return Unit((cosine - WeaponAimMinCosine) / (WeaponAimMaxCosine - WeaponAimMinCosine));
        }

        private static float HeadBearing(Vector2 delta, Vector3 facing)
        {
            var bearing = (float)Math.Atan2(facing.x * delta.y - facing.y * delta.x, facing.x * delta.x + facing.y * delta.y) * 57.29578f;
            return IsFinite(bearing) ? bearing : 0f;
        }

        private void EnsureSensorPose()
        {
            // Events can arrive before the first scheduled sensor sample (for
            // example a shot fired during spawn). Fall back to the body origin
            // instead of treating the world origin as the person.
            if (hasReadFrame || root == null) return;
            sensorOrigin = (Vector2)root.transform.position;
            var facing = root.transform.TransformVector(new Vector3(1f, 0f, 0f));
            var length = (float)Math.Sqrt(facing.x * facing.x + facing.y * facing.y);
            sensorFacing = facing;
            sensorFacingValid = IsFinite(length) && length > .0001f;
            if (sensorFacingValid)
            {
                sensorFacing.x /= length;
                sensorFacing.y /= length;
            }
        }

        private void HandleGunShot(object? sender, FirearmBehaviour firearm)
        {
            if (firearm == null || root == null || sensorsSuspended) return;
            EnsureSensorPose();
            var delta = firearm.BarrelPosition - sensorOrigin;
            var distance = delta.magnitude;
            if (!IsFinite(distance) || !IsFinite(delta.x) || !IsFinite(delta.y)) return;
            var reach = Mathf.Max(MinHearingRadius, visionRadius * ThreatHearingRadiusScale);
            if (distance > reach) return;
            var strength = Unit(1f - distance / reach);
            // The crack is audible from any direction; the flash is only a
            // visual cue when the muzzle is in the current frontal field.
            sensorMuzzleAudio = Mathf.Max(sensorMuzzleAudio, strength);
            var direction = WorldHorizontalBearing(delta, out var directionValid);
            if (directionValid)
            {
                sensorMuzzleDirection = direction;
                sensorMuzzleDirectionValid = true;
            }
            if (!sensorFacingValid || sensorFacing.x * delta.x + sensorFacing.y * delta.y <= 0f) return;
            sensorMuzzleCue = Mathf.Max(sensorMuzzleCue, strength);
            sensorMuzzleBearing = HeadBearing(delta, sensorFacing);
        }

        private void HandleExplosion(ExplosiveBehaviour explosive)
        {
            if (explosive == null || root == null || sensorsSuspended) return;
            EnsureSensorPose();
            var delta = (Vector2)explosive.transform.position - sensorOrigin;
            var distance = delta.magnitude;
            if (!IsFinite(distance) || !IsFinite(delta.x) || !IsFinite(delta.y)) return;
            var range = IsFinite(explosive.Range) && explosive.Range > 0f ? explosive.Range : 8f;
            var reach = range + visionRadius;
            if (distance > reach) return;
            // A wall between the body and the blast muffles the pressure wave
            // and fully blocks the flash; the flash also requires the blast to
            // be in the frontal field. One raycast per detonation event.
            var lineOfSight = HasBlastLineOfSight(explosive);
            var frontal = sensorFacingValid && sensorFacing.x * delta.x + sensorFacing.y * delta.y > 0f;
            var pressure = Unit(1f - distance / reach);
            if (!lineOfSight) pressure *= .25f;
            sensorBlastPressure = Mathf.Max(sensorBlastPressure, pressure);
            var flash = frontal && lineOfSight ? Unit(1f - distance / (range + 1f)) : 0f;
            sensorBlastFlash = Mathf.Max(sensorBlastFlash, flash);
            var direction = WorldHorizontalBearing(delta, out var valid);
            if (valid) sensorBlastDirection = direction;
            sensorHearingDamp = Mathf.Max(sensorHearingDamp, pressure * .9f);
            sensorVisionDamp = Mathf.Max(sensorVisionDamp, flash * .8f);
        }

        private bool HasBlastLineOfSight(ExplosiveBehaviour explosive)
        {
            var target = (Vector2)explosive.transform.position;
            var hitCount = Physics2D.LinecastNonAlloc(sensorOrigin, target, blastLinecastHits);
            if (hitCount == blastLinecastHits.Length) return false;
            for (var i = 0; i < hitCount; i++)
            {
                var hit = blastLinecastHits[i].collider;
                if (hit == null || IsOwnTransform(hit.transform)) continue;
                if (ReferenceEquals(hit.transform, explosive.transform) || hit.transform.IsChildOf(explosive.transform)) continue;
                return false;
            }

            return true;
        }

        private void ReadThreatTransients(ref SensoryFrame frame)
        {
            var now = Time.time;
            var dt = lastSensorTime <= 0f ? .1f : Mathf.Clamp(now - lastSensorTime, .001f, .5f);
            lastSensorTime = now;

            frame.MuzzleCue = sensorMuzzleCue;
            frame.MuzzleCueValid = sensorMuzzleCue > .001f;
            frame.MuzzleBearingDegrees = sensorMuzzleBearing;
            sensorMuzzleCue *= .25f;
            if (sensorMuzzleCue < .001f) sensorMuzzleCue = 0f;

            frame.MuzzleAudio = sensorMuzzleAudio;
            frame.MuzzleAudioValid = sensorMuzzleAudio > .001f && sensorMuzzleDirectionValid;
            frame.MuzzleDirection = sensorMuzzleDirection;
            sensorMuzzleAudio *= .45f;
            if (sensorMuzzleAudio < .001f) sensorMuzzleAudio = 0f;

            frame.BlastPressure = sensorBlastPressure;
            frame.BlastCueValid = sensorBlastPressure > .001f;
            frame.BlastDirection = sensorBlastDirection;
            frame.BlastFlash = sensorBlastFlash;
            sensorBlastPressure *= .35f;
            if (sensorBlastPressure < .001f) sensorBlastPressure = 0f;
            sensorBlastFlash *= .2f;
            if (sensorBlastFlash < .001f) sensorBlastFlash = 0f;

            sensorHearingDamp *= Mathf.Exp(-dt / 4f);
            sensorVisionDamp *= Mathf.Exp(-dt / 1.5f);
            frame.HearingDamp = Unit(sensorHearingDamp);
            frame.VisionDamp = Unit(sensorVisionDamp);
        }

        private void ReadFoodCue(ref SensoryFrame frame, Collider2D hit, PhysicalBehaviour physical, float distance, Collider2D? headCollider, ComponentDiscovery discovery)
        {
            if (!frame.FoodCuesValid || physical.isDisintegrated || !physical.gameObject.activeInHierarchy || !hit.enabled || hit.isTrigger || !hit.gameObject.activeInHierarchy || IsOwnTransform(physical.transform)) return;
            var identity = discovery.Identity;
            if (identity == null || identity.OriginalSpawnableAsset != pumpkinAsset) return;
            frame.FoodNearbyCue = Mathf.Max(frame.FoodNearbyCue, Unit(1f - distance / visionRadius));
            if (headCollider != null && headCollider.enabled && !headCollider.isTrigger && headCollider.IsTouching(hit)) frame.FoodContactCue = 1f;
        }

        private void AddVisualCandidate(ref SensoryFrame frame, Collider2D hit, NearbyScanState state, Vector2 delta, float distance)
        {
            if (!frame.GazeValid || distance <= .001f || state.Facing.x * delta.x + state.Facing.y * delta.y <= 0f) return;
            var slot = state.CandidateCount;
            if (slot == MaxVisualCandidates)
            {
                frame.VisionLimited = true;
                if (distance >= visualDistances[slot - 1]) return;
                slot--;
            }
            else state.CandidateCount++;
            while (slot > 0 && distance < visualDistances[slot - 1])
            {
                visualCandidates[slot] = visualCandidates[slot - 1];
                visualPoints[slot] = visualPoints[slot - 1];
                visualDistances[slot] = visualDistances[slot - 1];
                slot--;
            }
            visualCandidates[slot] = hit;
            visualPoints[slot] = hit.ClosestPoint(state.Origin);
            visualDistances[slot] = distance;
        }

        private void ReadLocalLights(ref SensoryFrame frame, Vector2 origin, ComponentDiscovery discovery)
        {
            // Only native light owners qualify. Arbitrary bright body sprites,
            // UI labels and particles are not guessed to be light sources.
            ReadNativeLightSprites(ref frame, origin, discovery.NativeLightSprites);
            ReadKnownLight(ref frame, origin, discovery.Glowtube?.LightSprite, 1f);
            ReadKnownLight(ref frame, origin, discovery.Bulb?.LightSprite, 1f);
            ReadKnownLight(ref frame, origin, discovery.Led?.LightSprite, 1f);
            ReadGroupedLights(ref frame, origin, discovery);
            ReadFlashlightAttachments(ref frame, origin, discovery.FlashlightAttachments);
        }

        private void ReadNativeLightSprites(ref SensoryFrame frame, Vector2 origin, LightSprite[] lights)
        {
            for (var i = 0; i < lights.Length; i++)
            {
                var light = lights[i];
                if (light != null) ReadLightSprite(ref frame, light.SpriteRenderer, origin, light.Brightness);
            }
        }

        private void ReadKnownLight(ref SensoryFrame frame, Vector2 origin, SpriteRenderer? renderer, float brightness)
        {
            if (renderer != null) ReadLightSprite(ref frame, renderer, origin, brightness);
        }

        private void ReadGroupedLights(ref SensoryFrame frame, Vector2 origin, ComponentDiscovery discovery)
        {
            var toggle = discovery.Toggle;
            if (toggle != null && toggle.LightObject != null)
            {
                ReadGroupedLightSprites(ref frame, origin, discovery.GroupLightSprites);
            }
            var floodlight = discovery.Floodlight;
            if (floodlight != null && floodlight.ToToggle != null && toggle?.LightObject == null)
            {
                ReadGroupedLightSprites(ref frame, origin, discovery.GroupLightSprites);
            }
        }

        private void ReadGroupedLightSprites(ref SensoryFrame frame, Vector2 origin, SpriteRenderer[] sprites)
        {
            for (var i = 0; i < sprites.Length; i++)
            {
                ReadLightSprite(ref frame, sprites[i], origin, 1f);
            }
        }

        private void ReadFlashlightAttachments(ref SensoryFrame frame, Vector2 origin, FlashlightAttachmentBehaviour[] attachments)
        {
            for (var i = 0; i < attachments.Length; i++)
            {
                var attachment = attachments[i];
                if (attachment == null || attachment.Lights == null) continue;
                foreach (var sprite in attachment.Lights) ReadLightSprite(ref frame, sprite, origin, 1f);
            }
        }

        private void ReadLightSprite(ref SensoryFrame frame, SpriteRenderer renderer, Vector2 origin, float brightness)
        {
            if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy ||
                renderer.sprite == null) return;
            if (sampledLightSprites.Contains(renderer)) return;
            if (sampledLightSprites.Count >= MaxLightSpritesPerSample) { frame.LocalLightLimited = true; return; }
            sampledLightSprites.Add(renderer);
            if (!TryReadLightContribution(renderer, origin, brightness, out var contribution)) return;
            frame.LocalLight = Mathf.Max(frame.LocalLight, contribution);
            frame.LocalLightSources++;
        }

        private Vector3 InitializeNearbyState(ref SensoryFrame frame, Transform head, out Collider2D? headCollider)
        {
            var brainLimb = head?.GetComponent<LimbBehaviour>();
            frame.FoodCuesValid = pumpkinAsset != null && brainLimb != null && brainLimb.HasBrain && IsConnectedLimb(brainLimb);
            headCollider = frame.FoodCuesValid && head != null ? head.GetComponent<Collider2D>() : null;
            var facing = head == null ? new Vector3() : head.TransformVector(new Vector3(1f, 0f, 0f));
            var facingLength = (float)Math.Sqrt(facing.x * facing.x + facing.y * facing.y);
            frame.GazeValid = brainLimb != null && brainLimb.HasBrain && IsConnectedLimb(brainLimb) && IsFinite(facing.x) && IsFinite(facing.y) && IsFinite(facingLength) && facingLength > .0001f;
            if (frame.GazeValid)
            {
                facing.x /= facingLength;
                facing.y /= facingLength;
                frame.GazeHeadingDegrees = (float)Math.Atan2(facing.y, facing.x) * 57.29578f;
            }
            return facing;
        }

        private static bool TryReadLightContribution(SpriteRenderer renderer, Vector2 origin, float brightness, out float contribution)
        {
            contribution = 0f;
            var color = renderer.color;
            if (!IsFinite(brightness) || brightness <= 0f || !IsFinite(color.r) || !IsFinite(color.g) || !IsFinite(color.b) || !IsFinite(color.a)) return false;
            var strength = Unit(color.grayscale * Unit(color.a) * brightness);
            if (strength <= 0f) return false;
            if (!TryGetLightFootprint(renderer, origin, out var point, out var centerX, out var centerY, out var extentX, out var extentY)) return false;
            var x = (point.x - centerX) / extentX;
            var y = (point.y - centerY) / extentY;
            var radiusSquared = x * x + y * y;
            if (!IsFinite(radiusSquared) || radiusSquared >= 1f) return false;
            contribution = strength * (1f - (float)Math.Sqrt(radiusSquared));
            return IsFinite(contribution) && contribution > 0f;
        }

        private static bool TryGetLightFootprint(SpriteRenderer renderer, Vector2 origin, out Vector2 point, out float centerX, out float centerY, out float extentX, out float extentY)
        {
            point = new Vector2();
            centerX = centerY = extentX = extentY = 0f;
            var scale = renderer.transform.lossyScale;
            if (!IsFinite(scale.x) || !IsFinite(scale.y) || Math.Abs(scale.x) < .00001f || Math.Abs(scale.y) < .00001f) return false;
            var bounds = renderer.sprite.bounds;
            point = (Vector2)renderer.transform.InverseTransformPoint(new Vector3(origin.x, origin.y, renderer.transform.position.z));
            if (renderer.flipX) point.x = -point.x;
            if (renderer.flipY) point.y = -point.y;
            if (!IsFinite(point.x) || !IsFinite(point.y) || !IsFinite(bounds.center.x) || !IsFinite(bounds.center.y) || !IsFinite(bounds.extents.x) || !IsFinite(bounds.extents.y) || bounds.extents.x <= 0f || bounds.extents.y <= 0f) return false;
            extentX = bounds.extents.x;
            extentY = bounds.extents.y;
            centerX = bounds.center.x;
            centerY = bounds.center.y;
            if (renderer.drawMode == SpriteDrawMode.Simple) return true;
            if (renderer.drawMode != SpriteDrawMode.Sliced && renderer.drawMode != SpriteDrawMode.Tiled) return false;
            var size = renderer.size;
            if (!IsFinite(size.x) || !IsFinite(size.y) || size.x <= 0f || size.y <= 0f) return false;
            centerX *= size.x / (2f * extentX); centerY *= size.y / (2f * extentY);
            extentX = size.x * .5f; extentY = size.y * .5f;
            return true;
        }

        private bool HasExternalLineOfSight(Vector2 origin, Vector2 targetPoint, Collider2D target, ref SensoryFrame frame)
        {
            var hitCount = Physics2D.LinecastNonAlloc(origin, targetPoint, visionLinecastHits);
            if (hitCount == visionLinecastHits.Length)
            {
                frame.VisionLimited = true;
                return false;
            }
            for (var i = 0; i < hitCount; i++)
            {
                var hit = visionLinecastHits[i].collider;
                if (hit == null || IsOwnTransform(hit.transform)) continue;
                return hit == target;
            }

            return false;
        }

        private string ClassifyVisualTarget(PhysicalBehaviour? physical, Collider2D collider)
        {
            if (physical == null)
            {
                return "object";
            }

            if (PersonConnectomeProjectileDetection.IsProjectile(collider))
            {
                return "projectile";
            }

            if (physical.GetComponentInParent<PersonBehaviour>() != null)
            {
                return "person";
            }

            if (physical.GetComponentInParent<AcidPoolBehaviour>() != null)
            {
                return "acid/hazard";
            }

            return "object";
        }

        private static void ReadVisualGeometry(ref VisualObservation frame, Collider2D collider, Vector2 origin, Rigidbody2D targetBody, Rigidbody2D anchorBody)
        {
            if (collider == null || targetBody == null || anchorBody == null || !IsFinite(targetBody.velocity.x) || !IsFinite(targetBody.velocity.y) || !IsFinite(anchorBody.velocity.x) || !IsFinite(anchorBody.velocity.y) || !IsFinite(anchorBody.angularVelocity)) return;
            var bounds = collider.bounds;
            var delta = (Vector2)bounds.center - origin;
            var distance = delta.magnitude;
            if (!IsFinite(bounds.extents.x) || !IsFinite(bounds.extents.y) || !IsFinite(delta.x) || !IsFinite(delta.y) || !IsFinite(distance) || distance <= .001f) return;
            var radius = Mathf.Max(Mathf.Abs(bounds.extents.x), Mathf.Abs(bounds.extents.y));
            if (radius <= .001f) return;
            var relativeX = targetBody.velocity.x - anchorBody.velocity.x;
            var relativeY = targetBody.velocity.y - anchorBody.velocity.y;
            var closing = -(relativeX * delta.x + relativeY * delta.y) / distance;
            const float DegreesPerRadian = 57.29578f;
            frame.AngularSize = 2f * (float)Math.Atan(radius / distance) * DegreesPerRadian;
            frame.Expansion = Mathf.Max(0f, 2f * radius * closing / (distance * distance + radius * radius) * DegreesPerRadian);
            // Retinal sweep changes when the head rotates, even for a stationary
            // object. Pure head rotation must not invent looming expansion.
            frame.AngularSpeed = Mathf.Abs((delta.x * relativeY - delta.y * relativeX) / (distance * distance) * DegreesPerRadian - anchorBody.angularVelocity);
            frame.GeometryValid = IsFinite(frame.AngularSize) && IsFinite(frame.Expansion) && IsFinite(frame.AngularSpeed);
            if (!frame.GeometryValid) frame.AngularSize = frame.Expansion = frame.AngularSpeed = 0f;
        }

        private static int GetVisualBand(float bearing)
        {
            if (bearing < -54f) return 0;
            if (bearing < -18f) return 1;
            if (bearing < 18f) return 2;
            if (bearing < 54f) return 3;
            return 4;
        }

        private static bool ContainsAny(string value, string[] fragments)
        {
            for (var i = 0; i < fragments.Length; i++)
            {
                if (value.IndexOf(fragments[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }

            return false;
        }

        private struct LimbHealthSample
        {
            public float Health, InitialHealth;
        }

        private void ReadExternalTemperature(ref SensoryFrame frame, PhysicalBehaviour physical, float distance)
        {
            if (physical == null || IsOwnPhysical(physical) || physical.rigidbody == null || physical.rigidbody.bodyType == RigidbodyType2D.Static)
            {
                return;
            }

            var distanceSignal = Mathf.Clamp01(1f - distance / visionRadius);
            frame.AmbientHeat = Mathf.Max(frame.AmbientHeat, AmbientTemperatureHeat(physical.Temperature) * distanceSignal);
            frame.AmbientCold = Mathf.Max(frame.AmbientCold, AmbientTemperatureCold(physical.Temperature) * distanceSignal);
        }

        private static void ReadAmbientTemperature(ref SensoryFrame frame, Vector2 origin)
        {
            var grid = AmbientTemperatureGridBehaviour.Instance;
            if (grid == null)
            {
                return;
            }

            var temperature = grid.GetTemperatureAtPoint(origin);
            if (!IsFinite(temperature))
            {
                return;
            }

            frame.AmbientHeat = Mathf.Max(frame.AmbientHeat, AmbientTemperatureHeat(temperature));
            frame.AmbientCold = Mathf.Max(frame.AmbientCold, AmbientTemperatureCold(temperature));
        }

        private void ReadExternalSound(ref SensoryFrame frame, PhysicalBehaviour physical, Vector2 origin, ref string audioSourceSummary, ComponentDiscovery discovery)
        {
            if (physical == null || IsOwnPhysical(physical) || physical.isDisintegrated || !physical.gameObject.activeInHierarchy) return;
            ReadExternalAudioSource(ref frame, physical, physical.MainAudioSource, origin, ref audioSourceSummary);
            var jukebox = discovery.Jukebox;
            if (jukebox != null) ReadExternalAudioSource(ref frame, physical, jukebox.audioSource, origin, ref audioSourceSummary);
            if (sampledAudioSources.Count >= MaxAudioSourcesPerSample) { frame.SoundLimited = true; return; }
            for (var i = 0; i < discovery.AudioSources.Length; i++)
            {
                var source = discovery.AudioSources[i];
                if (source == null) continue;
                if (sampledAudioSources.Count >= MaxAudioSourcesPerSample) { frame.SoundLimited = true; break; }
                ReadExternalAudioSource(ref frame, physical, source, origin, ref audioSourceSummary);
            }
        }

        private void ReadExternalAudioSource(ref SensoryFrame frame, PhysicalBehaviour physical, AudioSource audio, Vector2 origin, ref string audioSourceSummary)
        {
            if (audio == null || sampledAudioSources.Contains(audio)) return;
            if (sampledAudioSources.Count >= MaxAudioSourcesPerSample) { frame.SoundLimited = true; return; }
            sampledAudioSources.Add(audio);
            var sourceDelta = (Vector2)audio.transform.position - origin;
            var sourceDistance = sourceDelta.magnitude;
            if (physical == null || IsOwnPhysical(physical) || audio == null || !IsFinite(sourceDistance) || IsLikelySelfRootAudio(physical, audio, sourceDistance) ||
                IsOwnTransform(audio.transform) ||
                !audio.isPlaying || audio.mute || !audio.isActiveAndEnabled || !audio.gameObject.activeInHierarchy)
            {
                return;
            }

            var distanceSignal = Mathf.Clamp01(1f - sourceDistance / visionRadius);
            var signal = Unit(audio.volume) * distanceSignal;
            if (signal > frame.Sound)
            {
                frame.Sound = signal;
                winningAudioSource = audio;
                frame.SoundDirection = WorldHorizontalBearing(sourceDelta, out var soundDirectionValid);
                frame.SoundDirectionValid = soundDirectionValid;
                var sourceKind = physical.GetComponentInParent<PersonBehaviour>() == null ? "object" : "person";
                audioSourceSummary = "external " + sourceKind + " " + physical.name + "/" + audio.name + " d=" + sourceDistance.ToString("0.00") + " signal=" + signal.ToString("0.00") + " volume=" + Unit(audio.volume).ToString("0.00");
            }
        }

        private void ReadWinningSpectrum(ref SensoryFrame frame)
        {
            if (winningAudioSource == null || frame.Sound <= 0f) return;
            var sampleRate = AudioSettings.outputSampleRate;
            if (sampleRate <= 0) return;
            Array.Clear(spectrumBuffer, 0, spectrumBuffer.Length);
            try { winningAudioSource.GetSpectrumData(spectrumBuffer, 0, FFTWindow.Rectangular); }
            catch (UnityException) { return; }
            var binWidth = sampleRate / (2.0 * spectrumBuffer.Length);
            double total = 0, low = 0;
            for (var i = 1; i < spectrumBuffer.Length; i++)
            {
                var amplitude = spectrumBuffer[i];
                if (!IsFinite(amplitude) || amplitude < 0f) return;
                var energy = (double)amplitude * amplitude;
                total += energy;
                if (i * binWidth < 100.0) low += energy;
            }
            // Empty data can mean silence or Unity's not-yet-filled history.
            // Keep the existing broad playback proxy without guessing a band.
            if (total <= 0) return;
            frame.SoundLow = frame.Sound * (float)(low / total);
            frame.SoundHigh = frame.Sound * (float)((total - low) / total);
            frame.SoundSpectrumValid = IsFinite(frame.SoundLow) && IsFinite(frame.SoundHigh);
            if (!frame.SoundSpectrumValid) frame.SoundLow = frame.SoundHigh = 0f;
        }

        private static float WorldHorizontalBearing(Vector2 delta, out bool valid)
        {
            var distance = delta.magnitude;
            valid = IsFinite(delta.x) && IsFinite(delta.y) && IsFinite(distance) && distance > .001f;
            return valid ? Mathf.Clamp(delta.x / distance, -1f, 1f) : 0f;
        }

        private bool IsOwnPhysical(PhysicalBehaviour physical)
        {
            if (physical == null)
            {
                return true;
            }

            if (IsOwnTransform(physical.transform) || physical.GetComponent<PersonBehaviour>() == person || physical.GetComponentInParent<PersonBehaviour>() == person)
            {
                return true;
            }

            var limb = physical.GetComponentInParent<LimbBehaviour>();
            if (limb != null && limb.Person == person)
            {
                return true;
            }

            for (var i = 0; i < limbs.Count; i++)
            {
                var ownedLimb = limbs[i];
                if (ownedLimb != null && ownedLimb.PhysicalBehaviour == physical) return true;
            }

            return false;
        }

        private bool IsLikelySelfRootAudio(PhysicalBehaviour physical, AudioSource audio, float distance)
        {
            if (!IsRootName(physical.name) || !IsRootName(audio.name))
            {
                return false;
            }

            // Generic Root/Root sources without a PersonBehaviour have ambiguous
            // ownership. Conservatively exclude these possible self-audio artifacts
            // throughout the sensor radius; a name alone cannot prove ownership.
            return physical.GetComponentInParent<PersonBehaviour>() == null && distance <= visionRadius;
        }

        private static bool IsRootName(string value)
        {
            if (value == null || !value.StartsWith("Root", StringComparison.OrdinalIgnoreCase)) return false;
            var index = 4;
            while (index < value.Length)
            {
                if (value[index] == ' ') { index++; continue; }
                var end = value.IndexOf(')', index + 1);
                if (value[index] != '(' || end < 0 || end == index + 1 || !IsValidRootSuffix(value.Substring(index + 1, end - index - 1))) return false;
                index = end + 1;
            }
            return true;
        }

        private static bool IsValidRootSuffix(string suffix)
        {
            if (string.Equals(suffix, "Clone", StringComparison.OrdinalIgnoreCase)) return true;
            for (var i = 0; i < suffix.Length; i++)
            {
                var digit = suffix[i];
                if (digit < '0' || digit > '9') return false;
            }

            return true;
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static float Unit(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
            {
                return 0f;
            }

            return Mathf.Clamp01(value);
        }
    }
}
