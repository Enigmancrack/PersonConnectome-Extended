namespace Mod.Core
{
    /// <summary>
    /// Unity-free motor decoder output from the fly connectome.
    ///
    /// Every field is a fly-native request. Body-specific adapters may project
    /// these requests onto their own controls, but that projection is not part
    /// of the neural runtime contract.
    /// </summary>
    internal struct FlyMotorCommand
    {
        public float FlyForward, FlyYaw, FlyBackward, FlyHalt, FlyBrake, FlyEscape;
        public float FlyJump, FlyTakeoff, FlyLanding, FlyFlightPower, FlyFlightYaw, FlyWingMotor;
        public float FlyGroomAntenna, FlyGroomHead, FlyGroomLeg, FlyGroomAbdomen;
        public float FlyFeed, FlyCourtship, FlySong, FlySongPulse, FlyLegMotor, FlyLegMotorAsym;
        // Appended human motor-control channels. The populations that carry
        // them are new spiking tissue, so these are neural readouts rather
        // than adapter-side animation. Signed fields use the same R-positive
        // convention as FlyLegMotorAsym.
        public float PosturalTone, Righting, SupportLeft, SupportRight, CerebellarCorrection;
        public float WithdrawalHead, WithdrawalCore;
        public float WithdrawalArmLeft, WithdrawalArmRight;
        public float WithdrawalLegLeft, WithdrawalLegRight;
        // Sensorimotor core (appended regions): thalamic relay, cortical
        // motor command and basal-ganglia output. These are decoded neural
        // readouts, not adapter-side animation. Cortical arm/leg/core/head
        // channels are population vectors projected onto the substituted
        // body's limbs; the sign is the population's firing fraction.
        public float ThalamicRelay, CorticalDrive, BasalGangliaInhibition;
        public float CorticalArmLeft, CorticalArmRight, CorticalLegLeft, CorticalLegRight, CorticalCore, CorticalHead;
        // Human cortex readouts. Arousal is the ascending activation the
        // cortex depends on; Collapse is the pain cortex overwhelming it.
        // Program channels are decoded premotor outputs, not animation keys.
        public float Arousal, Collapse, Panic, Stagger;
        public float ThrashArms, ThrashLegs, Crouch, Kick, DodgeLeft, DodgeRight, BackOff, Approach;
        // Spinal swim oscillator readouts. Flex and extend are the two phases
        // of one spinal half-centre: the flex burst drives the inhibitory pool
        // that gates both phases, so the two channels alternate. They are
        // phases, not left/right limbs; the body projection applies a flex
        // request to both limbs and then an extend request.
        public float SwimFlex, SwimExtend, SwimBalance;
        // Survival signals derived from sensed hazard and startle, independent
        // of the connectome readout. Adapters choose how a body shows them.
        public float FlyFear, FlyFlinch;
        // Brainstem survival state. Survival is the 0..1 priority that gates
        // everything that is not about staying alive while oxygen, blood or
        // pain demand it; Gasp is the short pulse a surfaced body takes after
        // spending its oxygen reserve.
        public float Survival, Gasp;
        // Learned/body shutdown state: 0 = none, 1 = freeze, 2 = collapse,
        // 3 = hypoxia. Decoded from the inescapable sensor and oxygen, never
        // from a bare threat.
        public int Shutdown;
    }
}
