# Learning report

Numbers in this report were measured on the development machine with the game
closed (clean bench). They describe engineering behaviour, not biological
equivalence.

## What learns during play

Learning is always on. There is no setting that disables it, and the teacher
never writes to the connectome directly; it only shapes the phasic dopamine
signal and the plastic weights.

| layer | what changes | bounds |
| --- | --- | --- |
| Readout learning | Forward and yaw decoder weights over descending populations | Forward renormalizes to 1; yaw to 1.75 |
| Synaptic plasticity | Edges leaving annotated `input:*` populations | 0.25x-4x band, 200,000 distinct edges, homeostatic relaxation |
| Audio conditioning | Sound that precedes damage becomes frightening | 0 -> 1, extinction tau 30 s without harm |
| Visual conditioning | Sight of weapon/explosive that precedes damage becomes frightening | 0 -> 1, same extinction |
| Sensitization | Repeated pain lowers the pain threshold | 1.0 -> 2.5, decays over ~5 min |
| Painkiller relief | Native pain relief raises dopamine | Read-only observation of native pharmacology |
| Guarding | Loading an injured limb is penalized, guarding is rewarded | Per-tick teacher term |
| Righting | Vestibular error is rewarded only when angular motion opposes the tilt | Per-tick teacher term |
| Swimming | Ascent is rewarded, sinking and passive floating are penalized | Only while `UnderWater > 0` |

## Teacher signal

`LifBrain.Learning.cs` decomposes one scalar reward per tick:

```
posture + motion + escape + living + getUp
- harm - vital - fall - down - limb - freeze - spin
+ swimUp - swimSink - swimStill
+ guard - overuse + righting
```

Dopamine is the exponential moving average of the phasic deviation from the
slow baseline. Decoder updates move weight toward populations that were active
on a positive phase, then renormalize.

## Pretraining

`tools/Pretrain` runs a deterministic scenario corpus against the same brain
code and regenerates `src/Core/LearnedPolicy.g.cs`. It is fail-closed on unknown
arguments and must be run with `--dry-run` unless the policy is intentionally
regenerated.

The corpus covers pain, damage, fear conditioning and extinction, painkiller
relief, poison aversion, sedatives, stimulants, restorative liquids, inert
liquids, swimming up and sinking, weapon sight, gunshots, proximity detection,
liquid taste, righting-catch, withdrawal, guarding and walking economy. Shipped
initial weights are audio fear 0.450 and visual fear 0.250; the caps come from
the policy, not from a command-line prior.

## Persistence

Learned state is versioned and hash-guarded:

- payload: `PC_LEARNED v1`, forward weights, yaw weights, audio fear, visual
  fear, pain sensitivity, then an FNV-1a fingerprint;
- storage: Unity `PlayerPrefs` (`PersonConnectome.LearnedState`), because
  People Playground compiles mods with `RejectShadyCode` and rejects
  `System.IO.File` and `UnityEngine.Application`;
- restore is atomic: any version, length, hash or finite-value mismatch leaves
  the brain on the shipped prior;
- saving happens in `OnDestroy`; restoring happens in `Awake` after the brain
  loads.

## Measured cost (clean bench, game closed)

| metric | value | target | verdict |
| --- | --- | --- | --- |
| idle, per tick, p50 | 12.5 ms | - | ~0.8 ms per frame at 4 Hz idle |
| walk, per tick, p50 | 12.2 ms | <= 8 ms/tick | hardware limit of the 176k-neuron graph |
| learning cost, walk | -0.16 ms median (range -0.28..0.20) | <= 0.5 ms | PASS (within noise) |
| learning cost, threat | 0.28 ms median (range 0.13..0.36) | <= 0.5 ms | PASS |
| per-frame idle | ~0.8 ms | <= 2 ms | PASS |

The 8 ms per-tick target is not reachable on this machine: the price is paid by
the graph itself and is stable whether idle or walking. The ongoing-activity
stream keeps the graph busier than the old scheduled bouts, so the idle p50 is
higher than the 10.2 ms recorded before it. These figures were measured on the
base 176k-neuron carrier; the current payload appends the human-motor module.
The offline runtime bench with six people reports a six-person mean of 85.25 ms
(14.21 ms per person, p95 102.56 ms); that is a test-harness figure, not a
native in-game benchmark. Re-measure in the game before quoting exact timings.

## Gate results

- adapter tests: 98/98
- runtime tests: 100/100
- neural equivalence: OK (legacy IDs below 176,422 only; appended circuits have separate tests)
- structural gate: augmented raw FLYB prefix equals the base payload
- mod build: 0 errors, 0 warnings
- `dotnet format --verify-no-changes`: clean
- `git diff --check`: clean
- `scripts/ai/Test-ModSourceSafety.ps1`: PASS (23 scripts)
- deployed `1.5-human-motor`; packaged files byte-identical to deployed; `ppgmod doctor`: healthy
- `Test-GameCompilation.ps1`: not runnable here because the stale compiler record uses Windows `Z:` paths; the normal project build against the installed Managed assemblies succeeded (0 warnings, 0 errors)

## Known limits

- The fly connectome is translated to a humanoid ragdoll by an adapter. The
  adapter converts units and calls native joints; it does not decide behaviour.
- The appended vestibular, reticulospinal, proprioceptive, withdrawal and
  cerebellar circuits are synthetic spiking populations motivated by vertebrate
  organisation. They are not human connectome data, and their gains and tier
  thresholds still need in-game validation.
- Per-edge traces are not persisted; they relax to baseline within minutes.
- The shipped yaw readout is the re-calibrated 1.148 / 0.574 / 0.029 set,
  normalized to 1.75 rather than 1.0. First-session turning gain is therefore
  about twice the `1.3.1-human` value. In-game turning must confirm it does not
  overshoot; reverting only those three weights restores the older gain.
- In-game verification (F6, weapons, blast, drowning, shutdown, FPS) remains a
  manual step because the game is not launched by the agent.
