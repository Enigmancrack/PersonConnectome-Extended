# Neuroscience basis for brain-owned movement

This document records the research used to decide what the connectome may
compute itself and what the body must supply. It is an engineering rationale,
not a claim that the shipped graph is a human brain. The base graph is the adult *Drosophila* CNS (MaleCNS v1.0, 176,422 neurons / 6,287,749 edges). It supplies spiking dynamics, descending populations and plasticity motifs. A deterministic, self-contained synthetic module is appended after it (6,140 neurons / 125,941 edges across the appended modules) to supply the vertebrate-like functions the fly graph lacks. It is an engineering construction, not human connectome data. Human anatomy
is used only to choose which signals exist and which layer owns them.

## Principle

A behaviour is legitimate only if it can be traced to a neural channel that is
decoded every tick. The adapter may convert units, enforce actuator limits and
apply the body's own physics. It may not invent a movement the graph did not
request. Where the research says a pattern is generated below the brain
(spinal rhythm, passive arm swing, righting reflex), that pattern belongs to
the body or to a lower loop, not to a choreography table in the adapter.

## Evidence and mapping

| Function | Mechanism | Consequence for this mod | Where it lives |
| --- | --- | --- | --- |
| Cortical / descending control | Motor areas specify goal and trajectory; reticular and vestibulospinal paths supply postural tone; control is distributed, not one cable (Drew et al. 2004; Purves et al. 2001, ch. 17). | Decode a small command bus (forward, yaw, halt, limb drive, posture) rather than joint angles. A limb the graph does not drive must stay quiet. | `LifBrain.BuildFlyMotorCommand`, `PeoplePlaygroundPersonMotorMapper` |
| Basal ganglia action selection | Focused selection releases one program while inhibiting rivals (Mink 1996); vigor scales continuously with value and time cost (Choi et al. 2014; Herz et al. 2022); striatal output reaches the cord through the brainstem (Cregg et al. 2024). | Locomotion is a latching gate plus a continuous amplitude, never an enum with a fixed speed. Stopping is a neural halt/brake, not a timer. | `type:DNg60`, `type:DNg74_a/b`, `type:AN19A018`; `PopulateFlyRequests` |
| Cerebellum | Compares intended with actual movement, times activation and adapts feed-forward commands from climbing-fibre error (Neuroscience Online, UTHealth, ch. 5). | Error-driven gain adaptation is allowed; a canned gait phase is not. The body's own balance assist and the teacher's motion terms provide the error signal. | teacher `motion`, `righting`; plasticity in `LifBrain.Learning.cs` |
| Brainstem posture and locomotor initiation | The mesencephalic locomotor region starts, scales and terminates locomotion; reticulospinal and vestibulospinal cells carry tone and righting (Ryczko 2024; Gratsch et al. 2019; Purves et al. 2001). | One start/stop decision and a continuous drive. Vestibular error feeds a righting term instead of a fall animation. | `DriveDescendingModulation`, `righting` teacher term |
| Spinal rhythm | The isolated human lumbar cord produces locomotor-like bursts; the rhythm is spinal, its share of normal walking is debated (Minassian et al. 2017). | The walking cycle belongs to the game body (native gait), not to the mod. The brain sets whether and how hard to walk. | `PeoplePlaygroundPersonAdapter.ResolveWalkingRequest` |
| Stretch and withdrawal reflexes | Monosynaptic stretch reflexes begin near 20 ms; nociceptive withdrawal around 90-100 ms; both are phase-gated (Reschechtko & Pruszynski 2020; Willer 1977; Crenna & Frigo 1984). | A fast startle/withdrawal path must not wait for cortical planning. It drives brainstem halt and brake populations with one-tick latency. | `DriveDescendingModulation`; runtime reflex test |
| Proprioception | Spindles signal length and velocity, tendon organs signal force; they set reflex gain, not just report state (Proske & Gandevia 2012). | Joint position, motion and load are first-class inputs. Without velocity feedback a stance controller oscillates. | `input:joint-position`, `input:joint-motion`, `input:joint-load` |
| Vestibular control and balance | Balance re-weights vision, proprioception and vestibular input; otolith loss increases mediolateral sway (Horak 2006, 2009; Serrador et al. 2009). Load changes reflex gain (Ritzmann et al. 2015). | Tilt and angular velocity drive righting and posture. Water and low load are parameter changes to the same loop. | `input:gravity`, `righting`, swim teacher terms |
| Nociception and pain | Nociception and pain are distinct; pain is shaped by context, and descending inhibition is measurable (Raja et al. 2020; Sirucek et al. 2023). | Nociception is a sensor channel with a threshold. Pain is a separate affective scalar with sensitization and memory. Guarding redistributes load; it is not a limp clip. | `painSensitivity`, `guard`/`overuse` teacher terms |
| Autonomic arousal and defence | A central autonomic network couples arousal, respiration and behaviour; threat can suppress locomotion through the brainstem (Benarroch 1993; Tovote et al. 2015; Roseberry et al. 2019). | Arousal is one scalar that scales gains and thresholds. Threat clamps the locomotor drive instead of swapping an animation set. | `fearDrive`, `currentFear`, descending drives |
| Ongoing activity | Awake behaviour is continuously structured; there is no silent idle state (Neske 2015; Wiltschko et al. 2015). | Idle must be an attractor with stochastic micro-activity, not a scheduled bout. A point process drives small afferent populations; the graph decides the rest. | `DriveSpontaneousActivity` |
| Gait economy and arm swing | Preferred speed tracks metabolic cost and terrain (Gast et al. 2019); step transitions dominate cost (Donelan et al. 2002); arm swing is largely a passive pendulum response to trunk acceleration (Pontzer et al. 2009; Meyns et al. 2013). | Speed is a continuous neural amplitude. Arm swing must emerge from trunk physics and limb drive, never from a `walk * .35` formula. | `ResolveWalkingRequest`; mapper limb targets |

## The appended human motor module

The fly CNS has no analogue of the vertebrate vestibular nuclei, reticulospinal tract, spinal withdrawal circuit or cerebellar cortex. Without new tissue, these functions would have to be scripted in the adapter, which would violate the project rule that movement is decided by the graph. The augmentation therefore appends spiking populations and wiring, preserving the base graph byte-for-byte.

| Function | Research anchor | Synthetic implementation | What is deliberately not claimed |
| --- | --- | --- | --- |
| Vestibular postural tone and righting | Otolith/canal afferents drive vestibular nuclei; vestibulospinal and reticulospinal paths distribute tone (Horak 2006, 2009; Purves et al. 2001). | Four otolith tiers and two canal tiers per side, vestibular nuclei, inhibitory nuclei, vestibulospinal and reticulospinal output. | Human labyrinth tuning, semicircular-canal geometry or measured reflex gains. |
| Proprioceptive support | Spindles signal length/velocity, Golgi tendon organs signal force; load changes postural gain (Proske & Gandevia 2012; Ritzmann et al. 2015). | Side-aware position/motion/load tiers project to extensor, reticulospinal and support populations. | Muscle-specific spindle counts, fusimotor drive or calibrated stiffness. |
| Nociceptive withdrawal | Nociceptive flexion reflexes are spinal and phase-modulated; the crossed extensor path couples the opposite limb (Willer 1977; Crenna & Frigo 1984). | Four body regions x two sides, WDR and withdrawal neurons, flexor drive, crossed inhibition and contralateral extensor drive. | Pain affect, descending inhibition, receptor subtype or a measured reflex latency. |
| Cerebellar correction | Climbing-fibre error drives an internal model; Purkinje cells inhibit deep nuclei; deep nuclei correct ongoing movement (Neuroscience Online; Wolpert et al. 1998). | Inferior olive, granule/Golgi/Purkinje loop, deep nucleus, output through vestibular and reticulospinal cells only. | Human cerebellar microzones, LTD/STDP details or a validated forward model. |

The wiring is a fixed seeded topographic rule set. Counts, tiers and weights were chosen to produce stable spiking behaviour and testable directional responses, not fitted to biology. New `input:*` afferents are plastic under the same three-factor rule as the existing graph. Tier recruitment is thermometer-coded, so the encoder amplitude selects which afferents are active; the firing rate is still produced by the spiking graph. All new neurons carry synthetic soma coordinates for the diagnostic map.

This is the compromise the project claims: research decides which channels must exist and which layer owns them; the connectome decides each movement; the adapter only senses, normalizes and actuates. It is not a claim that the augmented graph is a human motor system.

## What was removed because of this research

- **Arm-swing formula.** The old mapper computed `armSwing` from leg filters
  and walk amplitude. Arm swing is mostly passive; the formula produced motion
  that read as animation. Arms now follow `FlyWingMotor` and `FlyFlightYaw`
  only.
- **Walk-to-core and walk-to-head blends.** Core and head targets now come from
  `FlyFlightPower`, `FlyFlightYaw`, jump/takeoff/landing and `FlyYaw`.
- **Fear/flinch walk multipliers.** Fear no longer scales the adapter's walk
  request. It drives the brainstem halt and brake populations, so stopping is
  decoded, not painted on.
- **Avoid blend and the constant walking floor.** `Avoid` reduced the walk
  request and the adapter then clamped it to a constant minimum. Walking vigor
  is now monotonic in the neural request: the native gate is the floor, the
  slope above it is the decoded amplitude.
- **Scheduled spontaneous bouts.** A 5-12 s timer with 0.8-1.6 s bouts was a
  script, not activity. It is now a stochastic point process (about 1.6
  events/s) of one to two ticks, seeded from the simulation tick.

## Limits

- **Scale and coverage.** The base graph is a fly CNS; humans have ~86 billion
  neurons and structures the fly lacks. The appended module supplies a few
  synthetic human motor motifs, not a scale model; it can supply architecture
  and testable loops, not human parameters.
- **Wiring is not dynamics.** The same connectivity produces different
  activity under different membrane and neuromodulatory state (Bargmann &
  Marder 2013). Reflex gains, arousal set-points and learning rates are
  engineering choices.
- **No body.** Autonomic arousal, pain affect and vestibular function are loop
  properties of brain, viscera and inner ear. Here the adapter supplies scalar
  game-body readings and the appended module supplies one possible loop; this
  is not a simulation of the inner ear, viscera or affective pain.
- **No biological cerebellar or basal ganglia homologue.** The base graph has
  no such structure. The appended cerebellar-like module is explicitly
  synthetic and is labelled as such; it is not a reconstruction of cerebellar
  cortex or basal ganglia, and the base mushroom body/central complex are not
  relabelled.
- **Not claimable.** Human reflex latencies, preferred gait speed, pain and
  fear experience, and "emotion" as a UI state. The honest claim is a spiking
  controller with descending commands, disinhibitory selection, error-driven
  calibration and continuous arousal, inspired by but not derived from human
  neuroanatomy.

## References

- Azevedo FA et al. (2009). Equal numbers of neuronal and nonneuronal cells make the human brain an isometrically scaled-up primate brain. *J Comp Neurol*.
- Bargmann CI & Marder E (2013). From the connectome to brain function. *Nat Methods*.
- Benarroch EE (1993). The central autonomic network. *Mayo Clin Proc*.
- Choi JES, Vaswani PA & Shadmehr R (2014). Vigor of movements and the cost of time in decision making. *J Neurosci*.
- Cregg JM, Sidhu SK, Leiras R & Kiehn O (2024). Basal ganglia-spinal cord pathway that commands locomotor gait asymmetries in mice. *Nat Neurosci*.
- Crenna P & Frigo C (1984). Evidence of phase-dependent nociceptive reflexes during locomotion in man. *Exp Neurol*.
- Donelan JM, Kram R & Kuo AD (2002). Mechanical work for step-to-step transitions. *J Exp Biol*.
- Dorkenwald S et al. (2024). Neuronal wiring diagram of an adult brain. *Nature*.
- Drew T, Prentice S & Schepens B (2004). Cortical and brainstem control of locomotion. *Prog Brain Res*.
- Gast K, Kram R & Riemer R (2019). Preferred walking speed on rough terrain. *J Exp Biol*.
- Gratsch S et al. (2019). A brainstem neural substrate for stopping locomotion. *J Neurosci*.
- Herz DM et al. (2022). Dynamic control of decision and movement speed in the human basal ganglia. *Nat Commun*.
- Horak FB (2006). Postural orientation and equilibrium. *Age Ageing*.
- Horak FB (2009). Postural compensation for vestibular loss. *Ann N Y Acad Sci*.
- Meyns P, Bruijn SM & Duysens J (2013). The how and why of arm swing during human walking. *Gait Posture*.
- Minassian K et al. (2017). The human central pattern generator for locomotion. *Neuroscientist*.
- Mink JW (1996). The basal ganglia: focused selection and inhibition of competing motor programs. *Prog Neurobiol*.
- Neske GT (2015). The slow oscillation in cortical and thalamic networks. *Front Neural Circuits*.
- Pontzer H et al. (2009). Control and function of arm swing in human walking and running. *J Exp Biol*.
- Proske U & Gandevia SC (2012). The proprioceptive senses. *Physiol Rev*.
- Purves D et al. (eds) (2001). *Neuroscience*, 2nd ed., ch. 17. Sinauer.
- Raja SN et al. (2020). The revised IASP definition of pain. *Pain*.
- Reschechtko S & Pruszynski JA (2020). Stretch reflexes. *Curr Biol*.
- Ritzmann R et al. (2015). Load dependency of postural control. *PLoS One*.
- Roseberry TK et al. (2019). Locomotor suppression by a monosynaptic amygdala to brainstem circuit. *bioRxiv* preprint.
- Ryczko D (2024). The mesencephalic locomotor region. *Neuroscientist*.
- Serrador JM et al. (2009). Loss of otolith function with age is associated with increased postural sway. *Neurosci Lett*.
- Sirucek L et al. (2023). Diffuse noxious inhibitory controls and conditioned pain modulation. *Pain*.
- Tovote P, Fadok JP & Lüthi A (2015). Neuronal circuits for fear and anxiety. *Nat Rev Neurosci*.
- Willer JC (1977). Comparative study of perceived pain and nociceptive flexion reflex in man. *Pain*.
- Wiltschko AB et al. (2015). Mapping sub-second structure in mouse behavior. *Neuron*.
- Wolpert DM, Miall RC & Kawato M (1998). Internal models in the cerebellum. *Trends Cogn Sci*.
