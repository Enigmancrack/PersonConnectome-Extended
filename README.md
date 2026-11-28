# Person Connectome Extended

> **Fork note.** This repository is a derivative of
> [TailsProwerWorks/PersonConnectome](https://github.com/TailsProwerWorks/PersonConnectome)
> by ShadowNineX (MIT). Upstream supplies the MaleCNS loader, the People
> Playground adapter and the base game wiring. This fork adds neural-only
> movement, learning and fear conditioning, the appended human
> sensorimotor/cortical/water/vestibular/cerebellar/basal-ganglia modules, the
> trainer, the brain panel and the 1.28 compatibility work. Details and the exact
> upstream commit: [UPSTREAM.md](UPSTREAM.md).


> **ARCHIVED — People Playground has ended C# mod support.**
>
> People Playground's developers have stopped supporting C# mods, and have said they
> intend to replace the modding/scripting system. That replacement has not shipped yet,
> and no date has been given for it.
>
> Person Connectome is a C# mod, so it cannot be loaded or maintained against current
> versions of the game. **This repository is archived and no longer maintained.** There
> will be no further updates, fixes or support; the existing code and releases remain
> available as-is for older game builds.
>
> Once the replacement scripting system is released, a new mod will be built for it in a
> separate repository. This one is kept archived as a reference and a record of the work.

A People Playground Human variation controlled by a bounded neural simulation using a **MaleCNS v1.0-derived fly connectome**. The bundled graph keeps the **176,422 neurons and 6,287,749 retained connections** of the thresholded fly derivative (synapse weight ≥5) and appends **synthetic human motor, sensorimotor, cortical (V1/A1/SMA), insula, corpus callosum, working-memory, water and swim circuits, plus cerebellum (efference copy) and basal ganglia Go/NoGo** of 6,140 neurons and 125,941 edges: **182,562 neurons / 6,413,690 connections** in total. The base subgraph is byte-identical; the appended module is engineered spiking tissue, not human connectome data. Neither is a biologically complete fly mind or a human brain.

## Play

1. Copy the contents listed by `src/mod.json`, `assets/README.txt`, the thumbnail and the PNG carrier into `People Playground/Mods/PersonConnectome`, or use the deployment script below.
2. Enable **Person Connectome** with **Shady Code Rejection enabled**.
3. Spawn **Human — Brain Linked** from **Entities**. It looks like a stock Human; only the name and description differ. Stock Humans are not modified.
4. Press **F6** to open the screen panel. **Prev / Next** selects a controlled person; its number and world coordinates identify it. New spawns reuse the lowest number freed by deletion, Undo or disabling a controller; existing people keep their numbers. The separate controlled count reports current registered people. **A- / A+** adjusts text size; **Collapse** keeps a small header visible. Drag the title bar to move the panel; drag its bottom-right corner to resize it smaller or larger. Use the mouse wheel or scrollbar within each page to reach all readings. The panel stays within the screen; sizing and position last for this session.

The panel is an opaque screen overlay. World lighting, walls, water, fire, camera rotation and zoom do not participate in its rendering. Native rendering and input interaction still require the [manual game checks](docs/manual-game-test.md).

- **Overview:** body state, local limb eligibility, submitted commands, and requested motor output. A request is not measured movement.
- **Senses:** normalized game readings and derived signals. Most values are 0..1, not HP points, degrees or physical units; raw native adrenaline is explicitly labeled. Unknown readings are explicitly marked where validity is tracked; unavailable effect channels do not create a positive signal.
- **Brain:** neural workload, derived population drives, spikes per processed tick and a soma activity map. The map displays every actual source neuron with finite soma coordinates, and its legend lists every superclass present in the asset. Colored flashes mark neurons that fired in the displayed capture; dark neurons do not establish inactivity. The X/Z projection preserves relative source coordinates and is not a human brain image; nearby positions can share pixels in the raster preview.
- **Stimulation:** per-person manual input override controls with Mixed/Manual only modes, normalized channel strengths, optional direction, continuous or bounded neural-tick pulses, live/effective input diagnostics and actual neural response summaries. See [manual stimulation](docs/manual-stimulation.md).

The panel shows the age of the last input sample, measured control-loop time, and skipped game time. It does not claim zero latency or a guaranteed real-time simulation rate. The display normally refreshes ten times per second of unscaled UI time (resizing can refresh it sooner) and can miss activity between captures; the history records every processed control tick.

## What controls the person

The game supplies health, body, environment and contact data. The adapter normalizes those readings, supported sensory encoders pass selected signals to the single `src/Core/LifBrain.cs` implementation and pinned sparse graph, and the decoder exposes the fly's own descending/motor-neuron request channels (forward, yaw, flight, grooming, feeding, courtship and song). The current People Playground body still consumes a separate, explicitly labeled Human adaptation of those channels; that projection is implemented in `src/Adapters/PersonMotorCommand.cs` and never relabels fly requests as biological human joints. The Overview bars never relabel fly requests as human joints.

There is no independent water-paddling oscillator or sensor-only escape command. Motor requests change by at most eight normalized units per elapsed game second (elapsed time capped at 0.25 seconds per step). This damps abrupt reversals; it does not prove effective walking, balance or swimming. Terminal state and unavailable/low consciousness clear motor requests immediately. The Minecraft adaptation now includes injury-event input, regional contact, coarse audio frequency bands, geometric looming/small-object cues, body-rotation input and filtered locomotor/turning readout, alongside the existing light, joint and hot/cold routes. [Adaptation coverage](docs/minecraft-adaptation.md) explains what can transfer to a game Human and what remains unsupported. Their input scales and fly-to-human motor decoder remain engineering choices. See the [exact mapping, measurements and limits](docs/sensory-mapping.md).

### Appended human motor module

The fly graph supplies spiking dynamics and descending populations, but it has no vertebrate vestibular nuclei, reticulospinal tract, spinal withdrawal circuit or cerebellar cortex. Those structures are appended as a self-contained, deterministic module after the last fly neuron. Existing rows, IDs and weights stay untouched, so the original MaleCNS subgraph remains bit-identical and legacy decoder behaviour is covered by a separate equivalence baseline.

The module is research-motivated but **synthetic**: a fixed seeded topographic rule set, not a human connectome recording. It provides:

- **Vestibular afferents and nuclei.** Otolith tiers encode signed tilt; canal tiers encode native angular velocity (+R/-L). Ipsilateral vestibulospinal and reticulospinal output drives postural tone, righting and support.
- **Proprioceptive afferents.** Side-aware joint position, motion and load recruit extensor and supportive tone through a separate tiered pathway.
- **Somatotopic nociception and withdrawal.** Sampled connected-limb injury supplies region (head/arms/legs/core) and side. A spinal WDR/withdrawal chain flexes the injured side and excites the contralateral extensor through a crossed inhibitory path. The old `PainRegion`/fly routing is unchanged; this channel is separate.
- **Cerebellar-like error correction.** Commanded walking is compared with achieved body motion. Climbing-fibre-like error reaches the inferior olive, granule/Purkinje/deep-nucleus loop and returns a bounded correction gain through vestibular and reticulospinal populations, not a direct withdrawal command.

All new sensory tiers use thermometer-code recruitment: tier *K* becomes active at a fixed amplitude fraction and every recruited afferent receives the same fixed current. New `input:*` afferents are plastic like the existing input populations. Decoder channels exposed to the adapter are `PosturalTone`, `Righting`, `SupportLeft/Right`, six region/side `Withdrawal*` values and `CerebellarCorrection`; none is a scripted animation or a direct joint angle.

## Learning

This fork adds bounded learning; it is not a claim of biological learning. Three
layers are separately observable and separately resettable:

- **Readout learning.** The forward and yaw decoders are convex mixes of descending
  populations. A phasic dopamine signal moves weight toward populations that were
  active, then renormalizes, so a request stays inside its documented range. The
  closest populations to the upstream reference are the starting point.
- **Synaptic plasticity.** Edges that leave annotated `input:*` populations are
  plastic. A three-factor Hebbian rule (post-synaptic trace × phasic dopamine) nudges
  them inside a 0.25×–4× band around their loaded weight, with a hard cap of 200,000
  distinct edges and a slow homeostatic relaxation. The post-synaptic trace decays
  over roughly five control ticks, so the coincidence window spans the refractory
  period rather than a single tick.
- **Fear and conditioning.** Loud transients startle (instant attack, ~1.2 s release).
  A sound that repeatedly precedes damage becomes frightening on its own. High fear or
  an active startle drives the brainstem halt/brake populations; a decoded halt clears
  walking, so stopping is produced by the graph rather than by scaling the walk request.

- **Persistence.** Decoder weights, conditioning strengths and pain sensitivity are
  saved between sessions through versioned, hash-guarded Unity `PlayerPrefs`. A
  corrupt or mismatched payload falls back to the shipped prior; per-edge traces
  are not persisted. There is no learning-off switch.

The automatic teacher separates dense survival terms from events. Posture and real
displacement (velocity above a small threshold) form the baseline; falls, get-ups,
vital hits, lost/disconnected limbs, freezing under threat and spinning in place are
event terms. Only the event terms, plus deviation from the slow baseline, drive phasic
dopamine, so merely existing in a stable pose is not a reward. Escape pays by
direction: motion away from a seen or heard threat pays full reward, motion toward it
pays a quarter, and rotating without displacement is penalised. A projectile in flight
is a predictor that drives escape; only an actual hit (damage event) is charged as
harm, so the teacher rewards fleeing before impact instead of making every threatened
action equally negative. The first tick snaps the baseline to the current state
instead of rewarding startup.

Normal behaviour is not a scripted idle animation. When the person is calm and upright,
ongoing background activity arrives as a stochastic point process (about 1.6 events per
second, each lasting one or two neural ticks) on one annotated afferent population
(gravity, joint position/motion/load, touch or auditory). The loaded connectome decides
what, if anything, reaches the motor populations; there is no fixed bout interval and no
fixed movement. The teacher's living term rewards forward displacement relative to gaze,
so activity that produces a net forward step is reinforced; a given event may still
decode as backward or produce no displacement. Threats, falls, knockdowns and
unconsciousness suppress the background activity. In a deterministic 900 s closed-loop bench with a
person-sized body model (walk = `person.Walk * 1.4`, joint-motion feedback, 0.1 s active
/ 0.25 s idle steps), learning-on moved **4.78 m** net from the 10 s mark versus **1.05 m**
with plasticity disabled. Forward travel was nearly equal (17.50 vs 18.33 m), but learning
suppressed backward reversals (276 vs 591 backward ticks; 12.98 vs 17.66 m), so the net gain
came from not undoing forward progress. It wrote 300,470 times to 38,285 edges (1,162 vs
1,160 events). The tick-weighted walking share is not comparable across rates: idle ticks
are 0.25 s while active ticks are 0.1 s, so learning-on shows 27.6% versus 33.5% ticks with
a nonzero walk request yet travels farther. This body model applies the neural request raw;
the game adapter additionally lifts any request into the native gait band, so the metre
figures are a relative learning measure, not in-game distance. The control loop runs at
10 Hz while an ongoing-activity event, fear, motion or escape is active and drops to 4 Hz
when the brain is quiet. The research mapping behind these choices, including what was
removed as scripted and what the fly graph cannot support, is in
[neuroscience basis](docs/neuroscience-basis.md).

Learning runs for the whole session without any reward, punishment or training-clock
keys. The shipped starting point, including an already-conditioned response to
gunfire, comes from the offline run in [docs/pretrain-report.md](docs/pretrain-report.md).
The event teacher is covered by runtime tests (fall/get-up, vital hit, limb loss,
direction-aware escape, spin, counterfactual and 1,500-tick boundedness). The hot
path stores post-synaptic traces lazily (tick stamp + precomputed decay) and keeps
learned-edge baselines in an open-addressing table instead of a dictionary. On the
loaded test machine the median paired delta is about 0 ms in the walk scenario and
0.4–0.5 ms in the threat scenario (roughly 200 plastic writes per tick), at the
0.5 ms/tick target within the bench's noise. The teacher/decoder/relaxation phase
itself is below 0.01 ms/tick; the measurable cost is the per-edge plastic write.

The Brain panel is hidden at start and never opens by itself; while it is closed
**nothing** is on screen (no tab, no mini header). Press **F6** to toggle it and
**X** in the panel header closes it fully. While closed there is no canvas
refresh, no map texture and no world label.
F6 is ignored while a text field has focus, so typing a stimulation value cannot
close the panel.

Plasticity writes go through the one shared graph, so learned synapse changes are
shared by every linked person in the session; each person keeps its own decoder
weights, traces and fear. The Brain page
shows the live dopamine, decoder, synapse and fear numbers. Offline fitting of the
forward decoder was **rejected**: descending activity does not separate safe from
injured states well enough to beat the upstream readout
([report](docs/pretrain-report.md)). The fear calibration and the yaw left/right
check are shipped.

Forward/backward and leg activity use 150 ms filters; turning uses 100 ms. Walking modes use hysteresis and a 250 ms minimum dwell, with immediate neural halt/brake and terminal suppression. An active walking mode publishes the decoded forward/backward amplitude; the adapter maps it monotonically above the native gate, so there is no fixed neural or final walk floor. This is an actuator mapping, not a raw neural reading. Filtered activity and the selected mode are displayed separately.

The adapter uses native `DesiredWalkingDirection` and `InfluenceMotorSpeed`. Optional grip APIs remain available, but the brain no longer interprets the fly MN9 feeding neuron as a human hand-grab command: zero grip requests leave an existing hold unchanged, while terminal/disabled cleanup explicitly releases it. Threat telemetry separates native body hazards, effective looming input, raw `DNp01-fired` activity and a qualified `escape-request`. A DNp01 spike alone does not prove danger: escape requires injury, body-hazard or looming evidence within 0.5 game seconds, plus movement permission. This local gameplay gate retains raw neural activity; looming can qualify before the body is harmed. An accepted neural escape also starts a 0.6-game-second native walking burst (smoothed request magnitude 0.7), retaining neural backward intent when present. This is an explicit Human adaptation, not a fly jump or guaranteed retreat from a known shooter. These APIs still execute game movement mechanics; removing native pose-menu actions alone does not establish exclusive neural control of native standing/balance. Fly wing, leg, flight and jump channels are always adapted in bounded form to available human joints. The Stimulation page's Neural limb override toggle is off by default; when enabled it controls only suppression of verified limb and pose-level upright/stumble assists. Gravity, joints, collisions and pose selection remain active. See [API compatibility](docs/api-compatibility.md) for the verified boundary. Limb names infer head/core/arm/hand/leg/foot roles. Explicit left/right takes priority; front maps to right and back to left as a game-plane convention; unknown sides receive the average channel.

The adapter converts normalized joint requests to degrees per second (default maximum 30), and multiplies walking intent by 2 before clamping to the ordinary -1..1 native request. These are adjustable component settings: `JointSpeedDegreesPerSecond` (0..120) and `WalkingRequestGain` (0..4). The installed game selects walking only at absolute request >=0.5 and decays that request by 1 unit/second. The adapter maps any nonzero neural request to `sign * (0.5 + magnitude * 0.5)`, so the native gate is the floor and the decoded amplitude sets the slope above it; there is no constant minimum speed or hazard scaling. Zero neural intent and disabled gains remain zero. The settings are engineering starting points requiring native tuning, not measured biological gains or a guarantee of walking. Native pose controls still contribute, and native brain damage can randomize applied joint speeds.

Eligibility is local: broken, disconnected, detached or otherwise locally failed limbs stop while healthy connected limbs remain available. Detached limbs remain known-owned for filtering and liquid diagnostics, but their physical, circulation and liquid readings do not control the remaining body. Wetness, submersion and the game's global `IsCapable` flag do not independently disable all limbs. Brain damage and unconsciousness are not death. Native `Braindead`, or finite average health ≤0.001, is terminal. Invalid average health suspends output without resetting the retained neural state or inventing death. Consciousness ≤0.8 or unavailable consciousness suppresses active output while nonterminal neural sampling continues.

Existing restorative requests remain engineered gameplay interventions: bounded regeneration boosts, explicit liquid-driven adrenaline adjustments and fire-intensity reduction. Adrenaline and extinguishing are applied as per-second rates using measured control elapsed time, so changing tick frequency does not multiply their strength for equal-duration runs. Native pain/shock no longer request chemical calming, and sensed adrenaline no longer amplifies itself. They are derived from sensed state, not evidence of neural healing. Regeneration cleanup restores only values still owned by this controller. Control adds no forces, damage/liquid injection, networking, shell execution, native interop or gameplay object spawning/deletion. There is no fallback demo graph. Learned state persists separately through `PlayerPrefs`; compatibility with native game saves is not established.

## What it senses—and the limits

- **Body:** native health, pain, shock, oxygen, consciousness, brain damage/death, wounds, blood, circulation, temperature, movement and limb state. Damage and minimum connected-limb health are derived quantities. Blood shows native per-limb min/max amounts and readable coverage; the relative deficit is the maximum connected-limb drop from its observed peak, not total blood lost or a pre-tracking health baseline. Invalid oxygen cannot become hypoxia; missing circulation is unknown.
- **Environment:** water/wetness, fire/burn, lava, acid contact, local ambient temperature and distance-attenuated dynamic-object heat/cold. The default ambient temperature 20 is neutral. Static geometry is excluded from the object-temperature pass. Nearby acid alone is not acid exposure.
- **Appended motor senses:** signed tilt, native angular velocity, side-aware joint position/motion/load and sampled injury region/side supply the new vestibular, proprioceptive and nociceptive tiers. The cerebellar error is derived from the last submitted walk request versus achieved body motion. These are engineered encoders for synthetic circuits; they do not measure human vestibular organs, muscle spindles or a human cerebellum.
- **Motion/contact:** falling uses downward native limb velocity with floor-contact gating. Vibration is a mechanical proxy; joint sensing reads connected native hinge angles/speeds. Signed velocity and tilt are explicitly labeled world/game projections. Known own limbs remain excluded from collision, nearby and audio detection after detachment; foot-floor impacts can still be self-generated contact.
- **Light:** ambient brightness plus a bounded nearby-light proxy for native tubes, bulbs and flashlight/floodlight groups. Enabled state, current sprite color and transformed footprint matter; turning or switching a lamp can change the existing light/ON/OFF input. This is approximate illumination, without exact texture or shadow sampling. See [local light sensing](docs/local-light-sensing.md).
- **Vision:** up to five nearest-visible collider observations in separate angular bands, selected from 16 candidates in a frontal 180-degree field that follows the connected head, including rotation and mirroring. Line of sight and combined ambient/local light determine the signal. Valid collider bounds and relative velocity provide approximate angular size, expansion and motion cues; measured head angular velocity is subtracted from visual sweep and also provides a separate visual-motion proxy under light. Each band contributes to visual feature inputs, with per-neural-side maximum pooling to avoid multiplying drive. Target names are conservative component classifications, not recognition or semantic eyesight. The 128-collider overlap and 16 visibility-query limits can miss objects in crowded scenes; partial searches are labeled. See [head-relative vision and turning](docs/head-relative-vision.md).
- **Audio:** active, unmuted external physical-object playback. Own sources and generic `Root/Root` artifacts are filtered. The strongest accepted source supplies a signed world-horizontal bearing, mapped to annotated left/right auditory neurons. This is an engineering projection, not head-relative localization or general biological hearing. When Unity provides a valid spectrum, the strongest accepted source also supplies coarse below/above-100 Hz energy bands. Empty or invalid spectrum data keeps broad playback detection without guessing a frequency. The Senses page retains the last detected source with real-time seconds since detection; current sound becomes zero when playback stops.
- **Projectiles:** native projectile components and collision/motion evidence. Penetrability alone is not evidence of a projectile.
- **Liquids and syringes:** reads every liquid already present in tracked native circulation, with explicit recognition of all 41 stock IDs in the inspected 1.27.17 game. Senses lists each identity and its highest concentration in a tracked limb. Verified IDs use documented exposure categories; custom/unregistered liquids remain exposure-only telemetry. Every recognised liquid also drives the existing gustatory `input:liquid` channel with an intensity-coded request, and the brain learns whether that taste predicts relief or harm from the body state that follows; native pharmacology stays untouched. Painkiller exposure additionally raises dopamine only when native pain actually falls. Water Breathing Serum is not water, and strength/durability serums do not request adrenaline. Native zombie state, pain, oxygen and other effects are read separately; exposure is not proof an effect happened. These are game-state readings and existing control constraints, not biological chemical recognition. No liquid is injected. See the [liquid mapping and limits](docs/api-compatibility.md#liquid-and-syringe-coverage).

Submerged hypoxia requires both submersion and a valid oxygen deficit; it does not prove that water caused the deficit. Smell, semantic perception and unsupported biological senses are not fabricated.

A newly observed health drop in a connected limb produces a one-sample `damage-event`. An explicitly engineered injury encoder stimulates touch populations; it does not change the native `pain` reading or measure a feeling. Spawn, invalid data, disconnection and recovery re-prime the baseline. An injury occurring entirely between samples may be missed.

The mod does not synthesize random telemetry or neural commands. Mapped readings feed the graph, and the graph feeds a heuristic motor decoder. Apart from the measured health-drop event above, internal health, pain, oxygen, zombie state and chemical identity remain readable telemetry and/or control constraints; they are not assigned invented sensory receptors. For example, `velocity` is native average speed divided by 10; `walk-request` is a submitted direction, so nonzero requests can coexist with zero sensed motion. Every eligible active neuron now receives its input/decay update. Overload means more than 24,000 spikes needed propagation in one tick; excess crossings are reported as dropped-spikes. It is not a frame-time measurement. The tested heavy-input cases no longer drop neural work; native performance still needs checking. See [scheduler measurements](docs/scheduler-performance.md).

## Build and verify

Requires .NET 10 SDK, PowerShell 7 for the offline script checks, and installed People Playground assemblies for the `net48` game project. No NuGet packages are required.

```powershell
dotnet format PersonConnectome.slnx --verify-no-changes --no-restore
dotnet build PersonConnectome.slnx -c Release
dotnet run --project tests/PersonConnectome.Runtime.Tests -c Release
dotnet run --project tests/PersonConnectome.Adapter.Tests -c Release
dotnet build src/PersonConnectome.Mod.csproj -c Release
pwsh -NoProfile -File scripts/ai/Test-ModSourceSafety.ps1
pwsh -NoProfile -File scripts/ai/Test-GameCompilation.ps1
pwsh -NoProfile -File scripts/ai/Test-DeployDiscovery.ps1
.\scripts\deploy\Deploy-Mod.ps1 -WhatIf
git diff --check
```

The runtime suite includes a structural gate that compares the raw FLYB prefix of the augmented payload with the base file, so a regression that rewrites an existing fly row fails. The legacy equivalence digest covers only neuron IDs below 176,422; appended circuits have their own behavioural tests. Rebuild the augmented graph with `dotnet run --project tools/Augment -c Release` before rebuilding the carrier if the augmentation rules change.

The source safety check parses every manifest script against the [documented rejection rules](https://wiki.studiominus.nl/details/shadyCodeRejection.html), including identifier tokens, forbidden namespaces and aliased imports. It does not disable rejection and does not substitute for a native load test.

The game-compilation check uses the exact assembly references in the installed compiler's `last_instructions` record. Run a mod compilation in the game first if that record is missing. It accepts `-GameInstall` or discovers Steam. This catches API-reference differences that an ordinary project build can miss, including unsupported IMGUI types. It emits only to memory, then runs the installed compiler's low-risk and high-risk semantic rejection scanners. It does not run the full compiler server or load the mod.

Deploy from an appropriately permitted PowerShell:

```powershell
.\scripts\deploy\Deploy-Mod.ps1
# Or select an installation explicitly:
.\scripts\deploy\Deploy-Mod.ps1 -GameInstall 'D:\Games\People Playground'
```

Discovery uses registered Steam paths and modern or legacy `steamapps/libraryfolders.vdf`. The resolved install is forwarded to MSBuild. `-GameInstall` takes precedence; an invalid explicit path fails rather than silently selecting another installation. `-WhatIf` validates the package and shows the destination/planned build without building or writing the game directory. `-NoBuild` is for an already verified build. Direct `dotnet` builds use the project default Steam directory unless `-p:PeoplePlaygroundInstall='D:\Games\People Playground'` is supplied.

Deployment copies manifest scripts, `mod.json`, a README with the current Git commit marker, the thumbnail and the PNG carrier, then verifies SHA-256. It removes the known stale raw `.flyb.gz` and any unlisted `.cs` source files under this mod directory, using `src/mod.json` as the source of truth; other game-directory files are preserved. Rebuild the carrier with `scripts/build/Build-ConnectomeCarrier.ps1`; the raw payload stays a build input and its identity constants must change deliberately before a different payload is accepted.

People Playground 1.28 (build 26411268) no longer compiles `mod.json` sources, so a deployment also needs the prebuilt `bin/PersonConnectome.dll` next to the sources and the local `PPGCompat` loader patch. The manifest now declares `"AssemblyName": "PersonConnectome"` to make that lookup deterministic. On Linux, `scripts/deploy/deploy-linux.sh` runs the deploy and copies `bin/<Configuration>/PersonConnectome.dll` into `Mods/PersonConnectome/bin/`; it also preflights the `PPGCompat` patch and exits with status 3 when the game is unpatched. On Windows, copy the assembly by hand after `Deploy-Mod.ps1` and `Package-Mod.ps1`. See [the 1.28 loading runbook](docs/one-point-two-eight.md) for the patch, expected `Player.log` lines and rollback.

To create the same folder layout as a distributable ZIP without touching a game install:

```powershell
.\scripts\deploy\Package-Mod.ps1
```

The archive is written to `artifacts/PersonConnectome-Mod.zip` by default. Pass `-OutputDirectory artifacts/PersonConnectome-Mod` when a folder is preferred; the directory must be empty. GitHub Actions uses that directory form and uploads the mod files as the `PersonConnectome-Mod` workflow artifact, avoiding a ZIP inside GitHub's ZIP wrapper for downloaded workflow artifacts.

## Code and attribution

For the contributor workflow, architecture guardrails, validation commands and recommended reasoning models, see [CONTRIBUTING.md](CONTRIBUTING.md).

- `src/Core/LifBrain.cs`: single authoritative sparse LIF simulation and decoder.
- `src/Adapters/PeoplePlaygroundPersonAdapter.cs` / `src/Adapters/PersonConnectomeLimbController.cs`: native sensing and local actuation.
- `src/Mod/PersonConnectomeController.cs`: Unity lifecycle, timing and collision probes.
- `src/Core/ConnectomeAssetIdentity.cs`: single source of truth for counts, dataset identity, payload hash and the legacy subgraph boundary.
- `tools/Augment/`: deterministic MaleCNS + human-motor payload builder and manifest.
- `src/Core/ConnectomeAsset.cs` and `src/Core/ConnectomeAssetReader.cs`: game texture-carrier/FLYB decoding and shared immutable graph data.
- `src/UI/BrainMap.cs` / `src/UI/StatusDisplay.cs`: bounded diagnostic sample and screen overlay.
- `src/Adapters/PeoplePlaygroundFlyAdapter.cs`: disabled future-body slot; see [fly adapter follow-up](docs/fly-adapter-follow-up.md).
- `tests/`: shipped sources linked against narrow doubles. These verify contracts, not Unity physics/rendering.

[Architecture](docs/architecture.md), [API compatibility](docs/api-compatibility.md), [provenance](docs/PROVENANCE.md), [survival physiology](docs/survival-physiology.md) and [manual checks](docs/manual-game-test.md) describe the boundaries.

The Male CNS dataset is attributed under **CC BY 4.0**; see `THIRD_PARTY_NOTICES`. This mod uses the prepared derivative from [fly-brain-minecraft](https://github.com/blendi-remade/fly-brain-minecraft), which also supplies the reference sensory population choices and locomotor readout weights and inspired the diagnostic display. Its millisecond integrator, flight/reflex machinery and physiological validation results are not reproduced here. The visualization here reads the existing asset and actual local runtime activity.

- [Male CNS Connectome project](https://male-cns.janelia.org/)
- [MaleCNS v1.0 downloads](https://male-cns.janelia.org/download/)
- [Pinned derivative asset](https://github.com/blendi-remade/fly-brain-minecraft/blob/main/src/main/resources/connectome/malecns-v1.0.flyb.gz)
- [Codex Connectome Data Explorer](https://codex.flywire.ai/) and [FlyWire/Codex background](https://codex.flywire.ai/about_flywire)
- [People Playground modding documentation](https://wiki.studiominus.nl/index.html)
- [Person Connectome source](https://github.com/TailsProwerWorks/PersonConnectome)

Body threat and neural escape remain visible in adjacent header columns, with independent clear/idle/requested states and colors. The native signal and manual-input indicator remain below them; the columns never replace each other.

Stock Pumpkin now supplies labeled nearby/head-contact gameplay cues to real ORN_DM1/DM2/VA2 and LB3b/c populations. Catalog identity is checked by original asset, not a renameable object label. Proximity includes walls; head contact requires an actual collision pair. This adds no measured odor/taste, eating, nutrition or direct food-to-walking behavior. Other items retain existing geometry, motion, contact, light, audio and temperature sensing. See [food, escape and blood checks](docs/food-escape-blood.md).

Visible firearms and explosives enter the existing small-object visual channel with proximity and geometric aim/fuse strength. Global gunshots, muzzle flashes and `ExplosiveBehaviour` detonations are latched between sensor reads, then decay; a blast also drives whole-body pressure, a light edge and temporary hearing/vision adaptation. These are engineered feature encoders into existing populations, not object recognition: the adapter never branches on a tag or name. Two learned traces pair the cues with sampled injury: gunshot sound raises conditioned audio fear, and a weapon/explosive sighting raises conditioned visual fear. Both start from offline-trained priors; the visual prior stays below the level that recruits the brainstem halt/brake populations, so a first sighting alerts without scripting flight, while repeated pairings can later drive a decoded stop. A counterfactual view without the cue does not recruit the learned fear. `SpikeGrenadeBehaviour` has no explosion event, so its fuse is read from `Ignited` and its real lamp state. See [sensory mapping](docs/sensory-mapping.md).

Hearing includes nearby jukebox music and attached object audio sources, with the same self-source filtering, current playback strength/direction and last-heard history. Global/menu music is outside the nearby-object sensor.
