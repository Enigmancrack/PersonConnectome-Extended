# Survival physiology (brainstem loop)

Behaviour in this mod is decoded from spiking populations. A real brain, however, does two
things the cortical readouts alone cannot express: it stops spending motor output on anything
that is not about staying alive, and it blacks out when the oxygen supply is gone. Both are
implemented as a brainstem-level loop over the already decoded channels, so the graph still
decides *what* the reflex is; nothing here animates a movement.

## Survival priority

`LifBrain.ApplySurvivalPriority` derives one graded value per tick:

```
survival = max( submerged hypoxia,
                oxygen deficit      (.55 -> .15 of the native oxygen level),
                pain  * .75,
                shock * .75 )
```

It is EMA-smoothed (τ ≈ 0.15 s) and published as `FlyMotorCommand.Survival` (0..1, mirrored on
`PersonMotorCommand`). While it is high, the programs that are not about survival are gated off
by `(1 - survival)`:

- cortical approach,
- courtship and song,
- feeding,
- all grooming channels.

The reflex channels (thrash, swim half-centre, withdrawal, panic, back-off, dodge) are left
untouched: they are what the graph already decided to do, and the mod does not amplify them.
This is why a drown­ing person in this mod stops exploring or wandering instead of fighting the
water with half its motor budget spent elsewhere.

## Oxygen blackout

The shutdown decode now has two triggers for state 3:

| trigger | meaning |
| --- | --- |
| `SubmergedHypoxia > .85` | head below the surface with almost no reserve left |
| `Oxygen < .12` (native reading valid) | the reserve is gone even with the head clear |

State 3 stops the body (the adapter's existing shutdown gate), which is the blackout: the person
goes limp, does not thrash, and cannot act until the native oxygen level recovers. Blacking out
from oxygen alone matters because a body can have its head above water and still be spent.

## Gasp

When the head is clear of water, the oxygen reading is known and below `.8`, and the survival
priority is above `.3`, the loop raises `Gasp` as a short pulse (attack 4/s, release 2/s). It is
a decoded state for the panel and for future body adapters; it does not move a limb on its own,
because People Playground has no respiration control to project it onto.

## Training

`tools/Train` has a `blackout` curriculum scenario and a `blackout-holdout`: the body drowns for
100 ticks with oxygen draining from 1 to 0, then surfaces. The reward pays thrash and swim while
oxygen is above `.35`, punishes thrash once it is gone, and pays the gasp and postural tone
after surfacing. The drowning-exhaustion contract gate still applies, and the bake is shrunk
toward the untrained weights when a full-strength snapshot would break it (see
`docs/training-report.md`).

## What this is not

- No scripted swim, no animation keys, no branch on an object name.
- No exact respiration model: gas exchange, blood CO2, bradycardia and laryngospasm are not
  simulated. Oxygen is the native game reading.
- The survival gate suppresses programs; it does not create the reflex. A weak neural reflex
  stays weak.

## Verification

- `HypoxicSurvival` (runtime): quiet body has zero survival priority and no gasp; a valid oxygen
  reading of `.3` raises the priority above `.3` and produces a gasp pulse at the surface.
- `ShutdownDecode` (runtime): hypoxia, inescapable pain, escapable pain and oxygen blackout
  decode to distinct states.
- Native behaviour (thrash-to-surface, blackout, limpness, gasp after surfacing) still needs the
  manual checklist; the offline harness cannot prove a usable native gait or drowning sequence.

## Cost of the survival bake

The bake that teaches the blackout round keeps more tissue firing than the previous one, and the
synthetic six-person bench in the runtime suite went from about 10.5 ms to about 13.5 ms per
person (dropped spikes stay at zero; a 25 ms reading came from measuring while a training pass was
competing for the CPU). `tools/Train` therefore measures wall-clock milliseconds per tick for the
untrained reference and for every shrink candidate and refuses a bake above `MaxProcessedRatio`
(1.25). `ProcessedCount` is useless as a proxy: the scheduler reports the same count for both
weight sets, so the budget is timed, exactly like the in-game bench.
