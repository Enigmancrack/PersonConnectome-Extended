# MaleCNS runtime provenance

The downloaded source payload is `assets/connectome/malecns-v1.0.flyb.gz`. The shipped payload is `assets/connectome/malecns-human-v1.flyb.gz`, produced deterministically by `tools/Augment`: it copies the entire MaleCNS base graph byte-for-byte and appends a self-contained synthetic human motor module. Because People Playground's Shady Code Rejection rules forbid direct file and binary-reader APIs in mod scripts, the exact compressed bytes of the shipped payload are packed into `assets/connectome/malecns-human-v1.png` and loaded with the documented `ModAPI.LoadTexture` API. Both raw payloads remain repository/build inputs; deployment copies only the PNG carrier. The game-facing loader accounts for Unity's bottom-to-top `Texture2D.GetPixels32()` ordering when reconstructing the original byte stream before decompression.

| Field | Value |
|---|---|
| Base dataset | `male-cns:v1.0` |
| Shipped dataset | `male-cns:v1.0+human-motor:v1+sensorimotor:v1+cortex:v1+water:v1+insula:v1+callosum:v1+workingmem:v1+cerebellum:v1+basalganglia:v1+dopamine:v1+trained:v1` |
| Source | [MaleCNS download page](https://male-cns.janelia.org/download/) |
| Prepared base derivative | [fly-brain-minecraft FLYB asset](https://github.com/blendi-remade/fly-brain-minecraft/blob/main/src/main/resources/connectome/malecns-v1.0.flyb.gz) |
| Retrieved | 2026-09-11 |
| Mod format | gzip-compressed FLYB v1, little-endian CSR |
| Base neurons / connections | 176,422 / 6,287,749 |
| Appended synthetic neurons / edges | 6,140 / 125,941 |
| Shipped neurons / connections | 182,562 / 6,413,690 |
| Threshold | connection synapse weight >= 5 (base graph) |
| Base compressed SHA-256 | `E33DF182BED7A6F3EA279DAF4790A82B05706D3D41E819A6A80C0473E8C559F3` |
| Shipped compressed SHA-256 | `F093635E3812BC8BCA55EF07AE9A7FFA0578D0469D0EF94B22EC282620EB2B8A` |
| Carrier PNG SHA-256 | `340DF06F9979F11C9A1D53D4075D0663B42436132BD44E04D4E1C080744B8867` |
| License | Male CNS base data CC BY 4.0; appended synthetic wiring is original repository code; see `THIRD_PARTY_NOTICES` |

## Transformations represented by the asset

The upstream preparation fetches MaleCNS/neuPrint neuron metadata and weighted
segment-to-segment connections, keeps edges at or above five synapses, removes
self-edges, sorts neurons by body ID, compacts external IDs to contiguous indexes,
and stores outgoing edges as CSR row pointers, target indexes, and 16-bit
synapse counts. Neuron metadata includes type, superclass, class, subclass,
neurotransmitter, side, neuromere, and related annotation tables. The asset
also contains the prepared retina table.

At runtime this repository independently reads the FLYB v1 layout, validates
the expected compressed SHA-256, dataset identity, exact neuron/edge/retina counts,
magic/version, CSR monotonicity, target bounds, and used metadata indexes. Synapse counts are converted to the normalized
LIF current used by this controller with `0.275 mV * 0.65 / 7 mV`; the
prepared file does not contain per-edge delays, so the runtime uses one
simulation-tick delay. Neurotransmitter signs from the asset are applied as
excitatory/inhibitory signs; the model is an engineering approximation, not a
claim that every fly synapse is represented biologically exactly.

## Synthetic human motor augmentation (2026-10-25)

The base fly graph has no vertebrate vestibular nuclei, reticulospinal tract, spinal withdrawal circuit or cerebellar-like correction loop. `tools/Augment` appends a deterministic, bilateral module after the last base neuron. It is a fixed seeded topographic rule set, not a human connectome recording, not a statistical model fitted to human data, and not a claim of biological equivalence. The base graph is never rewritten: every existing neuron column, CSR row, edge and weight is copied byte for byte, and new edges have both endpoints in the new neuron range. This is checked by a runtime structural test that compares the raw augmented FLYB prefix with the base file, and by a legacy output digest covering only IDs below 176,422.

The appended module contains synthetic `human_sensory`, `human_interneuron` and `human_motor` populations:

- vestibular otolith tiers (sustained tilt and vertical fall) and canal tiers (angular velocity);
- vestibular nuclei, inhibitory neurons, vestibulospinal and reticulospinal output, plus reticular inhibitory cells;
- side-aware proprioceptive position, motion and load tiers projecting to extensor/support circuits;
- four-region nociceptive tiers, spinal WDR/withdrawal neurons, crossed inhibitory neurons, flexors, extensors and support cells;
- an inferior olive, granule, Golgi, Purkinje and deep-nucleus loop driven by commanded-versus-achieved movement error.

New neurons use IDs starting at 10,000,000,000 and are appended at absolute indices 176,422 onward. They carry synthetic soma coordinates on a fixed grid so the diagnostic map can display them; these coordinates are not neuPrint measurements. Each group's count, side, region, superclass/class/subclass and every seeded wiring rule is recorded in `assets/connectome/human-motor-augmentation.json`. The graph archive is the compressed FLYB; the PNG is only a carrier.

The population design is motivated by established vertebrate organisation: vestibular and reticulospinal postural control, spinal nociceptive withdrawal with crossed extensor coupling, muscle spindle/Golgi tendon proprioception, and cerebellar climbing-fibre error/internal-model learning. Those references justify the existence of the channels; they do not validate the chosen counts, tier thresholds, weights or dynamics. The module is an engineering bridge that gives the substituted game body spiking, plastic tissue for functions the fly CNS lacks, not a reconstruction of human tissue.

Reproduce the payload with:

```powershell
dotnet run --project tools/Augment -c Release
pwsh -NoProfile -File scripts/build/Build-ConnectomeCarrier.ps1 `
  -InputPath assets/connectome/malecns-human-v1.flyb.gz `
  -OutputPath assets/connectome/malecns-human-v1.png `
  -ExpectedSha256 16AD0D5DF79FC5B889EE7E3973982F35DEDF078F661C5E69C3C169A604693EAA
```

The augmentation uses the same MaleCNS base attribution. It does not incorporate FlyWire CC BY-NC data, human connectome data or any new third-party dataset.

## Reproducibility and licensing boundary

The original MaleCNS acquisition requires the source's documented bulk files or
neuPrint access and may require an account/token. Mod never contacts the
network. Rebuilding the derivative must preserve the MaleCNS CC BY attribution,
the exact source dataset/version, the threshold and transformations above, and
must update the checksum and counts here. FlyWire CC BY-NC data is not mixed into
this asset.

## Diagnostic soma map

The base FLYB payload also contains interleaved float32 soma X/Y/Z coordinates (raw neuPrint voxel coordinates; NaN for missing positions), as documented by the upstream [FLYB builder](https://github.com/blendi-remade/fly-brain-minecraft/blob/main/tools/build_flyb.py). The base has 141,781 neurons with three finite coordinates. The shipped augmented payload adds 6,140 synthetic neurons with finite grid positions, for 147,921 located points. Mod preserves every finite position, retaining original compact neuron IDs and superclass categories. The diagnostic X/Z projection preserves relative coordinates with a common scale and does not invent positions for neurons without coordinates. All 182,562 graph neurons remain in the simulation; the appended soma positions are display aids, not measured anatomy.

Colored flashes correspond to displayed IDs in this runtime's actual fired set for the displayed capture. All located positions are retained, but the 256 x 320 raster can merge nearby points and zoom enlarges that raster rather than reprojecting source coordinates. The image is not a human-brain reconstruction, a membrane-voltage measurement or a complete activity recording. Whole-graph spike history and population fired/member bars are separate diagnostics. Their values are not asserted to be biological firing rates.

The [Minecraft brain view](https://github.com/blendi-remade/fly-brain-minecraft/blob/main/src/client/java/com/fruitfly/client/hud/BrainViewHud.java) inspired the requested presentation. This implementation uses the existing asset and a local Unity display; no Minecraft game mechanics, reflex controller or replacement connectome were imported. The display polish itself did not change the payload; the current carrier and counts are the human-motor payload documented above.

## Game liquid mapping provenance

The adapter's 41 stock liquid IDs come from static inspection of `Global.Awake` registration calls in the locally installed People Playground 1.27.17 assembly. Selected liquid effect methods were inspected to separate exposure from observed native effects, as recorded in api-compatibility.md. This is game integration metadata, not MaleCNS chemical-sense data. It does not change the connectome, source attribution, payload checksum or PNG carrier.

## Sensory and motor reference adaptation

The current C# encoders adapt named population choices, global luminance ON/OFF entry points, Hill-derived damage response, regional contact and geometric visual feature formulas from [SensoryEncoders.java](https://github.com/blendi-remade/fly-brain-minecraft/blob/main/src/main/java/com/fruitfly/brain/SensoryEncoders.java). Locomotor weights, filter time constants and mode-hysteresis structure refer to [MotorMap.java](https://github.com/blendi-remade/fly-brain-minecraft/blob/main/src/main/java/com/fruitfly/brain/MotorMap.java) and [MotorDecoder.java](https://github.com/blendi-remade/fly-brain-minecraft/blob/main/src/main/java/com/fruitfly/brain/MotorDecoder.java). Reviewed on 2026-09-12. The reference is [MIT licensed](https://github.com/blendi-remade/fly-brain-minecraft/blob/main/LICENSE), copyright 2026 Blendi Remade / fal.ai; the notice is preserved in THIRD_PARTY_NOTICES and shipped README.txt.

[Exact mapping and measured limits](sensory-mapping.md) separates source annotation, primary biological evidence and local engineering projection. New class/subclass/nerve indexes read existing asset columns; that 2026-09-12 update changed no neurons, edges, soma positions, compressed bytes or carrier pixels. The 2026-10-25 human-motor augmentation described above is a later, separate payload change. Internal liquid identity is game telemetry, not connectome chemical-receptor data. The existing tick integrator is retained; the reference's millisecond dynamics, flight/reflex controllers and validation results are not claimed for this mod.

Native health-drop sampling and bounds/velocity sensing were adapted for People Playground after reviewing the reference [WorldSenses.java](https://github.com/blendi-remade/fly-brain-minecraft/blob/main/src/main/java/com/fruitfly/entity/WorldSenses.java) and [FlyEntity.java](https://github.com/blendi-remade/fly-brain-minecraft/blob/main/src/main/java/com/fruitfly/entity/FlyEntity.java). The injury gain, human-region analogies, two-dimensional turning projection and walking actuator gate mapping are local engineering choices. Coarse audio bands use Unity source spectrum energy rather than Minecraft sound identifiers. The [coverage matrix](minecraft-adaptation.md) distinguishes these adaptations from unsupported fly actions, chemical senses and simulation dynamics. No scientific equivalence to the reference is asserted.

The 2026-09-14 scheduler follow-up preserves this asset byte-for-byte. It integrates all eligible active state before bounded propagation, so traces previously altered by dropped input integrations change. This is an execution-policy correction toward the existing discrete model, not new biological validation; see [scheduler-performance.md](scheduler-performance.md).

Local lamp sensing reads supported native light-sprite state into the existing scalar light channel. It changes neither the MaleCNS asset nor population selectors and is an engineered game-light proxy, not added retinal physiology. See [local-light-sensing.md](local-light-sensing.md).

Head-relative vision update (2026-09-14): the orientation/sensing feedback pattern was compared with upstream [WorldSenses.java](https://github.com/blendi-remade/fly-brain-minecraft/blob/main/src/main/java/com/fruitfly/entity/WorldSenses.java) and [FlyBody.java](https://github.com/blendi-remade/fly-brain-minecraft/blob/main/src/main/java/com/fruitfly/entity/FlyBody.java). The local implementation uses a bounded 2D frontal field and existing neural head requests. The upstream optional random exploration fallback was not imported. No connectome, soma, neuron membership or asset bytes changed. See [implementation and limitations](head-relative-vision.md).

The same update extends sensing to five 2D visual bands using existing native bounds/velocity/linecast data. Per-side maximum pooling and the 16-candidate budget are local engineering choices, not imported biological retinal geometry. No synaptic plasticity or learning has been introduced.

### Food mapping and escape actuator adaptation (2026-09-14)

The upstream [OdorTable.java](https://github.com/blendi-remade/fly-brain-minecraft/blob/main/src/main/java/com/fruitfly/entity/OdorTable.java) and [TasteTable.java](https://github.com/blendi-remade/fly-brain-minecraft/blob/main/src/main/java/com/fruitfly/entity/TasteTable.java) provide hand-built Minecraft item-to-population conventions. Our stock-Pumpkin proximity mapping to ORN_DM1/DM2/VA2 and head-contact mapping to LB3b/c are local gameplay choices using those population families, not a measured Pumpkin odor/taste signature (upstream includes pumpkin pie, not this raw stock item). No upstream nutrition/eating or fly-proboscis-to-human-grip behavior is imported. The 0.6-second qualified-DNp01 walking burst is also a local Human actuator adaptation. Existing MIT notice and MaleCNS CC BY 4.0 attribution remain; graph, weights, carrier and soma coordinates are unchanged by this follow-up.

## Version boundary

Sections above dated before 2026-10-25 describe the base-only MaleCNS payload and its earlier carrier. Unless a section explicitly says otherwise, all current counts, hashes and carrier names in this document refer to the appended `male-cns:v1.0+human-motor:v1` payload.
