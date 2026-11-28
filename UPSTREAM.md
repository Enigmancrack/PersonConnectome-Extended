# Upstream and modifications

This repository is **PersonConnectome Extended**, a derivative of
[`TailsProwerWorks/PersonConnectome`](https://github.com/TailsProwerWorks/PersonConnectome)
(MIT, Copyright (c) 2026 ShadowNineX), imported at upstream commit `fe45fa4`.

The upstream repository is archived: People Playground stopped supporting C#
mods and has not shipped the replacement scripting system. The upstream code is
kept here as the base, with the modifications listed below.

## What upstream provides

- The MaleCNS v1.0 graph derivation and the FLYB reader (`ConnectomeAssetReader`).
- The PNG carrier loader (`ModAPI.LoadTexture`, Shady Code Rejection compatible).
- The People Playground body adapter and the original game wiring.
- The project layout, provenance notes and the base carrier assets.

## What this fork adds

- **Neural-only movement.** Limb actuation is driven by the connectome; no
  scripted controller overrides it.
- **Learning and fear conditioning.** Runtime plasticity, offline pretraining and
  persisted learned state across sessions.
- **Appended synthetic modules.** Human motor, sensorimotor (thalamus, S1, M1),
  cortical (V1/A1/SMA), insula, corpus callosum, working memory, water/swim,
  cerebellum (efference copy), basal ganglia Go/NoGo and dopamine circuits.
  Shipped totals: **182,562 neurons / 6,413,690 connections**; the MaleCNS base
  subgraph (176,422 / 6,287,749) remains byte-identical.
- **Training pipeline.** `tools/Augment` builds the payload; the offline cortex
  trainer bakes a held-out-verified policy.
- **UI.** The F6 brain panel, telemetry layout, brain map and manual input.
- **Survival behaviour.** Brainstem priority, oxygen blackout, gasp recovery,
  drowning/thrash behaviour.
- **Compatibility work.** The 1.28 prebuilt-assembly load path and the Linux
  deployment preflight.

## Licence

Upstream is MIT. Modifications are MIT. The bundled MaleCNS data is CC BY 4.0;
see `THIRD_PARTY_NOTICES` and `docs/PROVENANCE.md`.

## Diffing against upstream

The first commit in this repository is the upstream import. Everything after it
is the fork's work:

```bash
git log --oneline 442a4fc..HEAD
git diff 442a4fc..HEAD --stat
```
