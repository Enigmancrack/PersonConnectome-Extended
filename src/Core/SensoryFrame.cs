namespace Mod.Core
{
    /// <summary>Unity-free snapshot of body and environment observations consumed by the LIF runtime.</summary>
    internal struct SensoryFrame
    {
        public bool Alive, BrainDead, HealthValid, OxygenValid, ConsciousnessValid, CirculationValid, DamageValid, VitalityValid, BloodValid;
        public float Pain, Damage, Bleeding, Health, Fire, Heat, Cold, Shock, Oxygen, SubmergedHypoxia;
        public float Wetness, UnderWater, Blood, Infection, Charge, AcidExposure;
        // Water depth relative to the local surface, measured at the head.
        // WaterDepth is 0 when the head is at or above the surface and 1 when
        // it is deep below it; WaterSurface marks the opposite state (body in
        // water, head clear, no floor contact) so the brain can tell sinking
        // from floating. Both are vertical geometry, not behaviour: the graph
        // decides what they mean.
        public float WaterDepth, WaterSurface;
        public bool WaterDepthValid;
        public float NativeBloodMinimum, NativeBloodMaximum;
        public int BloodSampleCount, BloodExpectedSamples;
        public float LiquidExposure, LiquidHazard, LiquidSedation, LiquidStimulation, LiquidHealing, LiquidWater;
        // PAIN KILLER is its own exposure route: the game natively lowers pain,
        // shock and seizures and raises numbness; the brain learns the relief.
        public float LiquidPainkiller;
        // The remaining inert/unknown exposures. They are sensed as a weak
        // chemosensory event but must not fabricate an effect.
        public float LiquidOther;
        public float Nearby, NearbyDirection, Vision, Light, Touch, Impact, Vibration, Sound, AmbientHeat, AmbientCold, LimbLoss, Breakage, JointStress, NeuralJointLoad;
        public float AmbientLight, LocalLight;
        public int LocalLightSources;
        public bool LocalLightLimited;
        public bool FoodCuesValid;
        public float FoodNearbyCue, FoodContactCue;
        public float Consciousness, Adrenaline, Velocity, Rotation, Proprioception, Fall, Projectile, Unconscious;
        public float Balance, Heartbeat, BrainDamage, Seizure, Frozen, Paralysis, Numbness, Vitality, LungDamage;
        public float SoundDirection, VisionDirection, VisualApproach, SignedTilt, JointPosition, JointMotion, VelocityX, VelocityY, VelocityZ;
        public bool SoundDirectionValid, VisionDirectionValid, TiltValid, JointSensingValid, VelocityValid, VelocityZValid, LightValid;
        // Side-aware proprioception: the appended human circuits need to know
        // which limb carries the load, not only the body-wide maximum.
        public float JointPositionLeft, JointPositionRight, JointLoadLeft, JointLoadRight;
        public bool SideJointSensingValid;
        // Commanded-versus-achieved movement mismatch. The adapter derives it
        // from its own last motor request and the native body motion; the brain
        // only routes it into the cerebellar error afferents.
        public float CerebellarError;
        public float GazeHeadingDegrees, VisionHeadBearingDegrees;
        public bool GazeValid, VisionHeadBearingValid, VisionLimited;
        public bool VisualFieldValid;
        public VisualObservation ViewClockwiseOuter, ViewClockwiseInner, ViewFront, ViewCounterclockwiseInner, ViewCounterclockwiseOuter;

        public readonly VisualObservation ViewAt(int index)
        {
            switch (index)
            {
                case 0: return ViewClockwiseOuter;
                case 1: return ViewClockwiseInner;
                case 2: return ViewFront;
                case 3: return ViewCounterclockwiseInner;
                case 4: return ViewCounterclockwiseOuter;
                default: return default;
            }
        }

        public void SetView(int index, VisualObservation observation)
        {
            switch (index)
            {
                case 0: ViewClockwiseOuter = observation; break;
                case 1: ViewClockwiseInner = observation; break;
                case 2: ViewFront = observation; break;
                case 3: ViewCounterclockwiseInner = observation; break;
                case 4: ViewCounterclockwiseOuter = observation; break;
            }
        }

        public float DamageEvent, TouchHead, TouchArms, TouchLegs, TouchCore;
        public float VisualAngularSize, VisualExpansion, VisualAngularSpeed, AngularVelocity;
        public bool RegionalTouchValid, VisualGeometryValid, AngularVelocityValid;
        public float SoundLow, SoundHigh;
        public bool SoundSpectrumValid;
        public bool SoundLimited;
        public float InternalBleeding, Circulation, Disconnected, Wounds;
        public float Lava, BurnProgress, Stabbed, PhysicalContact, Weightless, Sliding;

        // P1 threat features. These are engineered sensory encoders, not new
        // neurons: LifBrain routes them into existing annotated populations.
        // A sensor may classify a firearm/explosive component; the meaning of
        // that class is still learned from coincidence with DamageEvent.

        // P2 pain localization: the bearing of the last damage source and the
        // body region it maps to (0=head, 1=arms, 2=legs, 3=core). The brain
        // routes the pain drive into the matching regional touch population.
        public bool PainSourceValid;
        public float PainBearing;
        public int PainRegion;
        // Appended human nociceptive afferents use their own somatotopic
        // channel so the original fly pain routing stays byte-identical.
        // Region: 0=head, 1=arms, 2=legs, 3=core, -1=diffuse/unknown.
        // Side: 0=both/centre, 1=left, 2=right.
        public int NociceptiveRegion;
        public int NociceptiveSide;
        // P3 shutdown: inescapable threat (no passable direction + both legs
        // pinned + enclosed). A collapse may only be decoded from this, never
        // from a bare threat. EscapeRoutes is the count of passable directions.
        public bool Inescapable;
        public int EscapeRoutes;
        public bool WeaponCueValid;
        public float WeaponCue, WeaponBearingDegrees, WeaponAim;
        public bool ExplosiveCueValid;
        public float ExplosiveCue, ExplosiveBearingDegrees, ExplosiveFuse;
        public float ExplosiveBlinkOn, ExplosiveBlinkOff;
        public bool MuzzleCueValid;
        public float MuzzleCue, MuzzleAudio, MuzzleBearingDegrees;
        public bool MuzzleAudioValid;
        public float MuzzleDirection;
        public bool BlastCueValid;
        public float BlastPressure, BlastFlash, BlastDirection;
        // Temporary sensory adaptation after a blast, 0 = unaffected.
        public float HearingDamp, VisionDamp;
        // P4 human-relevant visual classifications. The adapter classifies a
        // target as person/projectile/object and reports the strongest one;
        // the meaning of each class is still learned by the brain, never
        // hardwired. Bearings are head-relative degrees, positive = right.
        public bool PersonCueValid;
        public float PersonCue, PersonBearingDegrees, PersonApproach;
        public bool ProjectileCueValid;
        public float ProjectileBearingDegrees, ProjectileApproach;
        public bool ObjectCueValid;
        public float ObjectCue, ObjectBearingDegrees, ObjectDistance;
        // Cliff sensing: a probe ahead of the body found no ground below.
        // Near = edge within arm's reach, far = edge within a step.
        public bool CliffCueValid;
        public float CliffCue, CliffNear, CliffBearingDegrees, CliffDistance;
        // Per-region joint angles (0..1) for the somatotopic cortex. Head and
        // core have no side; arms and legs report each side separately.
        public bool RegionalJointValid;
        public float JointAngleHead, JointAngleCore;
        public float JointAngleArmsLeft, JointAngleArmsRight, JointAngleLegsLeft, JointAngleLegsRight;
        // Grip pressure per hand (1 = holding an object).
        public bool GripValid;
        public float GripLeft, GripRight;
    }

    internal struct VisualObservation
    {
        public bool Observed, GeometryValid;
        public float Strength, BearingDegrees, Approach, AngularSize, Expansion, AngularSpeed;
    }
}
