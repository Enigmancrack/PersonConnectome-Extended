# Cortex training report

Offline pre-seeding run for the appended human cortex. The tool drives the
real brain through closed-loop scenarios with a minimal body model, lets the
always-on three-factor plasticity learn, and keeps the snapshot that improves
the held-out scenarios most. The curriculum covers survival (swim, drowning,
dodge, cliff) and human body behaviour (startle-and-settle, get up after a
knockdown, correct a lean without flailing, withdraw a pained arm, and the
drowning blackout with its gasp recovery).

| metric | value |
| --- | --- |
| baseline holdout score | 82.638 |
| best holdout score | 83.948 |
| changed plastic edges | 20308 |
| contract shrink factor | 1.00 |
| scheduler ms/tick (baseline -> bake) | 19 -> 21 (1.08x) |
| bake kept | yes |
| source sha256 | D4390E09EC2ABC1DD580B0866E7D1CB3342BA6A0118DEC5D48DF9444CEECE510 |

A kept bake is applied by the augment tool on the next payload rebuild
(dataset identity gains +trained:v1). In-game plasticity remains always on.
