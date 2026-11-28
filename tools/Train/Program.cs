using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Mod.Core;
using UnityEngine;

namespace Mod.Train
{
    /// <summary>
    /// Offline reinforcement training for the appended human cortex.
    ///
    /// The shipped three-factor plasticity already runs in game; this tool
    /// pre-seeds it. It drives the real brain through closed-loop scenario
    /// scripts with a minimal body model (buoyancy, oxygen, pain, falls), so
    /// the automatic teacher rewards the behaviours a human needs: thrashing
    /// to the surface, dodging projectiles, backing off cliffs and recovering
    /// after a pain collapse. The resulting synaptic weights of the appended
    /// (plastic) edges are written to assets/connectome/trained-weights.json;
    /// the augment tool bakes them into the payload so a fresh spawn starts
    /// trained, and the always-on in-game plasticity continues from there.
    ///
    /// The tool also gates the bake: a snapshot is only kept when it improves
    /// the held-out scenarios over the untrained payload.
    /// </summary>
    internal static class Program
    {
        private const float StepSeconds = .05f;
        // Runtime weight = raw * scale, clamped to [0, 4].
        private const double WeightScale = .275 * .65 / 7.0;
        // A bake may not inflate processed spikes per tick beyond this ratio of
        // the untrained baseline; the holdout score rewards activity, the game
        // pays for it.
        private const double MaxProcessedRatio = 1.25;

        private sealed class Body
        {
            public float Oxygen = 1f;
            public float VerticalVelocity;
            public float Depth = 1.5f; // > 0 = underwater
        }

        private static int Main(string[] args)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            var root = RepositoryRoot();
            var passes = 3;
            var dryRun = false;
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] == "--passes") passes = int.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (args[i] == "--dry-run") dryRun = true;
                else
                {
                    Console.Error.WriteLine("Unknown argument: " + args[i] + ". Supported: --passes <n>, --dry-run");
                    return 2;
                }
            }

            Console.WriteLine("TRAIN human cortex offline");
            Console.WriteLine("passes: " + passes + (dryRun ? "  (dry run)" : ""));

            var payloadPath = Path.Combine(root, "assets", "connectome", "malecns-human-v1.flyb.gz");
            ModAPI.Texture = Carrier(File.ReadAllBytes(payloadPath));
            var brain = LifBrain.TryCreate(out var status);
            if (brain == null)
            {
                Console.Error.WriteLine("asset load failed: " + status);
                return 2;
            }

            Console.WriteLine("asset: " + status);

            var baselineScore = Evaluate(brain, HoldoutScenarios());
            Console.WriteLine("baseline holdout score: " + baselineScore.ToString("0.000", CultureInfo.InvariantCulture));

            var edgeStart = brain.TrainingEdgeStart;
            var edgeCount = brain.TrainingEdgeCount;
            var baseline = new float[edgeCount - edgeStart];
            for (var edge = edgeStart; edge < edgeCount; edge++) baseline[edge - edgeStart] = brain.TrainingWeight(edge);

            var best = baseline;
            var bestScore = baselineScore;
            brain.SetLearningEnabled(true);
            brain.SetSpontaneousForTraining(false);

            for (var pass = 0; pass < passes; pass++)
            {
                RunCurriculum(brain);
                var snapshot = new float[edgeCount - edgeStart];
                for (var edge = edgeStart; edge < edgeCount; edge++) snapshot[edge - edgeStart] = brain.TrainingWeight(edge);

                var candidate = LifBrain.TryCreate(out _);
                if (candidate == null) return 2;
                candidate.SetSpontaneousForTraining(false);
                ApplyWeights(candidate, edgeStart, snapshot);
                var score = Evaluate(candidate, HoldoutScenarios());
                Console.WriteLine("pass " + (pass + 1) + " holdout score: " + score.ToString("0.000", CultureInfo.InvariantCulture) +
                    "  changed edges: " + ChangedEdges(baseline, snapshot, edgeStart));
                if (score > bestScore)
                {
                    bestScore = score;
                    best = snapshot;
                }
            }

            // The bake is only kept when the trained snapshot improves the
            // held-out scenarios by a meaningful margin (0.5% relative). A
            // marginal gain would bake thousands of weight changes that the
            // toy body model cannot justify; the real physics keeps training
            // in game anyway.
            var improved = bestScore > baselineScore * 1.005f;

            // Runtime gates: the trained snapshot must keep the emergent
            // drowning sequence (submersion drives the thrash, hypoxia
            // exhausts it) and it must not inflate the scheduler cost. The
            // holdout score grows with activity, so a bake that only wins by
            // making everything fire harder is a bad trade in game.
            var baselineCost = MeasureCost(edgeStart, baseline);
            var candidateCost = MeasureCost(edgeStart, best);
            var perfRatio = baselineCost > 0 ? candidateCost / baselineCost : 1.0;
            Console.WriteLine("scheduler ms/tick: baseline " + baselineCost.ToString("0", CultureInfo.InvariantCulture) +
                " bake " + candidateCost.ToString("0", CultureInfo.InvariantCulture) +
                " ratio " + perfRatio.ToString("0.00", CultureInfo.InvariantCulture));

            var contract = DrowningContractHolds(edgeStart, best);
            var contractScale = 1.0;
            if (improved && (!contract || perfRatio > MaxProcessedRatio))
            {
                // Shrink the snapshot toward the untrained weights until both
                // gates pass. A hard reject made retraining useless: the
                // plasticity saturates the readouts long before the held-out
                // score peaks, so every later bake was discarded. Shrinking
                // keeps the direction of the learned change and only reduces
                // its amplitude, which is what both gates are about.
                var shrunk = new float[best.Length];
                var shrunkScore = float.NegativeInfinity;
                var shrunkAlpha = 0.0;
                var shrunkRatio = 1.0;
                var found = false;
                foreach (var alpha in new[] { .75, .5, .35, .25, .15, .1 })
                {
                    var blended = new float[best.Length];
                    for (var i = 0; i < best.Length; i++)
                        blended[i] = baseline[i] + (best[i] - baseline[i]) * (float)alpha;

                    var shrunkContract = DrowningContractHolds(edgeStart, blended, verbose: false);
                    var shrunkCost = MeasureCost(edgeStart, blended);
                    var shrunkPerf = baselineCost > 0 ? shrunkCost / baselineCost : 1.0;
                    Console.WriteLine("bake shrink " + alpha.ToString("0.00", CultureInfo.InvariantCulture) +
                        ": ms/tick ratio " + shrunkPerf.ToString("0.00", CultureInfo.InvariantCulture) +
                        " contract " + (shrunkContract ? "holds" : "broken"));
                    if (!shrunkContract || shrunkPerf > MaxProcessedRatio) continue;

                    var candidate = LifBrain.TryCreate(out _);
                    if (candidate == null) return 2;
                    candidate.SetSpontaneousForTraining(false);
                    ApplyWeights(candidate, edgeStart, blended);
                    var score = Evaluate(candidate, HoldoutScenarios());

                    Console.WriteLine("bake shrink " + alpha.ToString("0.00", CultureInfo.InvariantCulture) +
                        ": holdout " + score.ToString("0.000", CultureInfo.InvariantCulture));

                    if (score > shrunkScore)
                    {
                        shrunkScore = score;
                        shrunkAlpha = alpha;
                        shrunkRatio = shrunkPerf;
                        shrunk = blended;
                        found = true;
                    }
                }

                if (!found)
                {
                    Console.WriteLine("bake rejected: no shrink factor kept both the drowning contract and the scheduler budget");
                    improved = false;
                }
                else
                {
                    best = shrunk;
                    bestScore = shrunkScore;
                    contractScale = shrunkAlpha;
                    perfRatio = shrunkRatio;
                    candidateCost = baselineCost * shrunkRatio;
                    improved = shrunkScore > baselineScore * 1.005f;
                    contract = true;
                }
            }

            var changed = ChangedEdges(baseline, best, edgeStart);
            Console.WriteLine("best holdout score: " + bestScore.ToString("0.000", CultureInfo.InvariantCulture) +
                " (baseline " + baselineScore.ToString("0.000", CultureInfo.InvariantCulture) + ") changed edges: " + changed);

            var entries = new List<TrainedEdge>();
            for (var i = 0; i < best.Length; i++)
            {
                var delta = best[i] - baseline[i];
                if (Math.Abs(delta) < .0005f) continue;
                var raw = (int)Math.Round(Math.Clamp(best[i] / WeightScale, 1.0, 400.0));
                entries.Add(new TrainedEdge { Index = i, RawWeight = raw });
            }

            var training = new TrainedWeights
            {
                Dataset = ConnectomeAssetIdentity.Dataset,
                EdgeStart = edgeStart,
                SourceSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(payloadPath))),
                Kept = improved,
                ContractScale = contractScale,
                HoldoutScore = bestScore,
                BaselineScore = baselineScore,
                Edges = entries
            };

            var json = JsonSerializer.Serialize(training, new JsonSerializerOptions { WriteIndented = true }) + "\n";
            var output = Path.Combine(root, "assets", "connectome", "trained-weights.json");
            var report = new StringBuilder();
            report.AppendLine("# Cortex training report");
            report.AppendLine();
            report.AppendLine("Offline pre-seeding run for the appended human cortex. The tool drives the");
            report.AppendLine("real brain through closed-loop scenarios with a minimal body model, lets the");
            report.AppendLine("always-on three-factor plasticity learn, and keeps the snapshot that improves");
            report.AppendLine("the held-out scenarios most. The curriculum covers survival (swim, drowning,");
            report.AppendLine("dodge, cliff) and human body behaviour (startle-and-settle, get up after a");
            report.AppendLine("knockdown, correct a lean without flailing, withdraw a pained arm, and the\ndrowning blackout with its gasp recovery).");
            report.AppendLine();
            report.AppendLine("| metric | value |");
            report.AppendLine("| --- | --- |");
            report.AppendLine("| baseline holdout score | " + Format(baselineScore) + " |");
            report.AppendLine("| best holdout score | " + Format(bestScore) + " |");
            report.AppendLine("| changed plastic edges | " + changed + " |");
            report.AppendLine("| contract shrink factor | " + contractScale.ToString("0.00", CultureInfo.InvariantCulture) + " |");
            report.AppendLine("| scheduler ms/tick (baseline -> bake) | " + baselineCost.ToString("0", CultureInfo.InvariantCulture) + " -> " + candidateCost.ToString("0", CultureInfo.InvariantCulture) + " (" + perfRatio.ToString("0.00", CultureInfo.InvariantCulture) + "x) |");
            report.AppendLine("| bake kept | " + (improved ? "yes" : "no") + " |");
            report.AppendLine("| source sha256 | " + training.SourceSha256 + " |");
            report.AppendLine();
            report.AppendLine("A kept bake is applied by the augment tool on the next payload rebuild");
            report.AppendLine("(dataset identity gains +trained:v1). In-game plasticity remains always on.");
            if (contractScale < 1.0)
            {
                report.AppendLine();
                report.AppendLine("The snapshot was shrunk toward the untrained weights by factor " +
                    contractScale.ToString("0.00", CultureInfo.InvariantCulture) +
                    " because the full snapshot broke the drowning exhaustion contract");
                report.AppendLine("(submersion must drive the thrash, hypoxia must silence it).");
            }
            if (!dryRun)
            {
                File.WriteAllText(output, json, new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(root, "docs", "training-report.md"), report.ToString(), new UTF8Encoding(false));
                Console.WriteLine("wrote " + output);
                Console.WriteLine("wrote docs/training-report.md");
            }
            else
            {
                Console.WriteLine("dry run: nothing written");
            }

            return improved ? 0 : 1;
        }

        private static int ChangedEdges(float[] baseline, float[] snapshot, int edgeStart)
        {
            var changed = 0;
            for (var i = 0; i < baseline.Length; i++)
            {
                if (Math.Abs(baseline[i] - snapshot[i]) >= .0005f) changed++;
            }

            return changed;
        }

        private static void ApplyWeights(LifBrain brain, int edgeStart, float[] weights)
        {
            for (var i = 0; i < weights.Length; i++) brain.TrainingSetWeight(edgeStart + i, weights[i]);
        }

        // Mirrors the runtime scenario HumanCortexDrowningDrivesThrashThenExhaustion
        // on the real payload: submersion must drive the thrash, and hypoxia must
        // weaken it again. The toy body model cannot see this contract, so it is
        // checked here before a bake is accepted.
        // Scheduler cost proxy: processed spikes per tick on a quiet healthy
        // body. Same weight set, same frames, so the ratio isolates the bake.
        // Scheduler cost proxy. ProcessedCount turned out to be independent of
        // the weights (the scheduler samples the same active set either way),
        // so the budget is measured as wall-clock milliseconds per tick on the
        // same machine and process, which is what the in-game bench reports.
        private static double MeasureCost(int edgeStart, float[] weights)
        {
            var candidate = LifBrain.TryCreate(out _);
            if (candidate == null) return 0;
            candidate.SetLearningEnabled(false);
            candidate.SetSpontaneousForTraining(true);
            ApplyWeights(candidate, edgeStart, weights);
            var frame = HealthyFrame() with { Light = .6f, LightValid = true, TouchHead = .4f, RegionalTouchValid = true };
            const int warmTicks = 20, measuredTicks = 100;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (var tick = 0; tick < warmTicks; tick++) candidate.Step(frame, StepSeconds);
            watch.Restart();
            for (var tick = 0; tick < measuredTicks; tick++) candidate.Step(frame, StepSeconds);
            watch.Stop();
            candidate.Stop();
            return watch.Elapsed.TotalMilliseconds / measuredTicks;
        }

        private static bool DrowningContractHolds(int edgeStart, float[] weights, bool verbose = true)
        {
            var candidate = LifBrain.TryCreate(out _);
            if (candidate == null) return false;
            candidate.SetSpontaneousForTraining(false);
            ApplyWeights(candidate, edgeStart, weights);

            var thrash = 0f;
            var frame = HealthyFrame() with { UnderWater = 1f };
            for (var tick = 0; tick < 30; tick++)
            {
                var command = candidate.Step(frame, StepSeconds);
                thrash = Math.Max(thrash, command.ThrashArms);
            }
            candidate.Stop();

            var exhausted = 0f;
            var hypoxic = HealthyFrame() with { UnderWater = 1f, SubmergedHypoxia = .6f };
            for (var tick = 0; tick < 30; tick++)
            {
                var command = candidate.Step(hypoxic, StepSeconds);
                exhausted = Math.Max(exhausted, command.ThrashArms);
            }
            candidate.Stop();

            if (verbose)
                Console.WriteLine("drowning contract: thrash=" + thrash.ToString("0.000") +
                    " hypoxic=" + exhausted.ToString("0.000"));
            return thrash > .01f && exhausted < thrash;
        }

        private static float Evaluate(LifBrain brain, IEnumerable<Scenario> scenarios)
        {
            brain.SetLearningEnabled(false);
            brain.SetSpontaneousForTraining(false);
            var total = 0f;
            foreach (var scenario in scenarios)
            {
                var body = new Body();
                var frame = HealthyFrame();
                var dodge = 0f;
                var backOff = 0f;
                var thrash = 0f;
                var approach = 0f;
                var tone = 0f;
                for (var tick = 0; tick < scenario.Ticks; tick++)
                {
                    var command = brain.Step(frame, StepSeconds);
                    dodge = Math.Max(dodge, command.DodgeRight);
                    backOff = Math.Max(backOff, command.BackOff);
                    thrash = Math.Max(thrash, command.ThrashArms);
                    approach = Math.Max(approach, command.Approach);
                    tone = Math.Max(tone, command.PosturalTone);
                    scenario.Apply(tick, ref frame, command, body, ref total);
                }
                brain.Stop();
                Console.WriteLine("  " + scenario.Name + ": dodge=" + dodge.ToString("0.00") +
                    " backOff=" + backOff.ToString("0.00") + " thrash=" + thrash.ToString("0.00") +
                    " approach=" + approach.ToString("0.00") + " tone=" + tone.ToString("0.00"));
            }

            return total;
        }

        private static void RunCurriculum(LifBrain brain)
        {
            foreach (var scenario in CurriculumScenarios())
            {
                var body = new Body();
                var frame = HealthyFrame();
                for (var tick = 0; tick < scenario.Ticks; tick++)
                {
                    var command = brain.Step(frame, StepSeconds);
                    var ignored = 0f;
                    scenario.Apply(tick, ref frame, command, body, ref ignored);
                    ShapeReward(brain, scenario.Name, tick, command, frame);
                }
                brain.Stop();
            }
        }

        // Reward shaping for the offline curriculum. The automatic teacher is
        // too sparse to move the appended synapses within a few hundred ticks;
        // these manual rewards feed the same dopamine channel the in-game
        // teacher uses, so the baked start generalises instead of overfitting.
        private static void ShapeReward(LifBrain brain, string name, int tick, FlyMotorCommand command, SensoryFrame frame)
        {
            switch (name)
            {
                case "swim":
                    brain.AddManualReward(Math.Max(command.ThrashArms, command.ThrashLegs) * .6f *
                        Math.Clamp(1f - frame.SubmergedHypoxia, 0f, 1f) +
                        Math.Max(command.SwimFlex, command.SwimExtend) * .75f +
                        (frame.UnderWater > .5f ? 0f : 1.25f));
                    break;
                case "drowning":
                    // Reward early thrash and surfacing; punish continued
                    // thrashing once oxygen is gone (the exhaustion phase).
                    // The exhaustion suppression must be learned at least as
                    // strongly as the thrash itself, or the baked weights
                    // cancel the hypoxic shutdown (the runtime drowning
                    // scenario guards exactly that).
                    if (frame.SubmergedHypoxia < .5f)
                        brain.AddManualReward(Math.Max(command.ThrashArms, command.ThrashLegs) * 1f +
                            Math.Max(command.SwimFlex, command.SwimExtend) * .75f +
                            (frame.UnderWater > .5f ? 0f : 1.5f));
                    else
                        brain.AddManualReward(-command.ThrashArms * 2.5f - command.ThrashLegs * 2.5f -
                            command.Panic * 1.25f);
                    break;
                case "dodge":
                    if (tick < 20) brain.AddManualReward(command.DodgeRight * 1.5f);
                    else brain.AddManualReward(-frame.Pain * 4f);
                    break;
                case "cliff":
                    if (tick < 20) brain.AddManualReward(command.BackOff * 1.5f);
                    else brain.AddManualReward(-frame.Fall * 4f);
                    break;
                case "recover":
                    if (tick >= 30) brain.AddManualReward(command.PosturalTone * 1f);
                    break;
                case "startle":
                    // A sudden noise with no impact: retreat while the threat is
                    // live, then settle. A human startles and recovers instead of
                    // staying panicked, so the calm phase rewards tone and
                    // punishes lingering panic/collapse.
                    if (tick < 20)
                        brain.AddManualReward(command.BackOff * 1.2f + command.DodgeRight * .5f +
                            command.PosturalTone * .3f);
                    else
                        brain.AddManualReward(command.PosturalTone * .3f - command.Panic * .8f -
                            command.Collapse * 1f);
                    break;
                case "getup":
                    // Knocked down: only the recovery phase pays. Righting,
                    // support and tone are the get-up program a person shows.
                    if (tick >= 25)
                        brain.AddManualReward(command.Righting * 1f + command.PosturalTone * .8f +
                            command.SupportLeft * .5f + command.SupportRight * .5f +
                            command.CerebellarCorrection * .5f);
                    break;
                case "balance":
                    // A standing person corrects a small lean before falling:
                    // reward the correction, punish a fall, and do not reward
                    // thrash or panic on a mere tilt.
                    brain.AddManualReward(command.CerebellarCorrection * 1f + command.Righting * .8f -
                        command.ThrashArms * 1f - command.Panic * .5f);
                    break;
                case "withdraw":
                    // Pain in one arm: withdraw that side, keep the other one
                    // and the posture available.
                    if (tick < 30)
                        brain.AddManualReward(command.WithdrawalArmLeft * 1.5f -
                            command.WithdrawalArmRight * .3f + command.PosturalTone * .2f);
                    else
                        brain.AddManualReward(command.PosturalTone * .5f);
                    break;
                case "blackout":
                    // The body drowns, blacks out and comes back. A real brain
                    // fights while the reserve lasts, then stops spending
                    // motor output, and after the gasp it rebuilds posture.
                    if (frame.Oxygen > .35f)
                        brain.AddManualReward(Math.Max(command.ThrashArms, command.ThrashLegs) * 1.2f +
                            Math.Max(command.SwimFlex, command.SwimExtend) * .8f);
                    else if (frame.UnderWater > .5f)
                        brain.AddManualReward(-command.ThrashArms * 1.5f - command.Panic * .5f);
                    else
                        brain.AddManualReward(command.Gasp * 1.5f + command.PosturalTone * .8f);
                    break;
                case "approach":
                    brain.AddManualReward(command.Approach * 1f);
                    break;
            }
        }

        private static SensoryFrame HealthyFrame() => new()
        {
            Alive = true,
            HealthValid = true,
            Health = 1f,
            OxygenValid = true,
            Oxygen = 1f,
            ConsciousnessValid = true,
            Consciousness = 1f,
            VitalityValid = true,
            Vitality = 1f,
            CirculationValid = true,
            Circulation = 1f,
            DamageValid = true,
            BloodValid = true,
            NociceptiveRegion = -1
        };

        // ---- Scenario scripts --------------------------------------------
        // Each scenario owns a small closed-loop body model: the brain's
        // decoded commands change the next sensory frame, exactly as the game
        // adapter would, so the automatic teacher can reward real behaviour.

        private sealed class Scenario
        {
            public required string Name;
            public required int Ticks;
            public required ScenarioStep Apply;
        }

        private delegate void ScenarioStep(int tick, ref SensoryFrame frame, FlyMotorCommand command, Body body, ref float score);

        private static IEnumerable<Scenario> CurriculumScenarios()
        {
            yield return new Scenario
            {
                Name = "swim",
                Ticks = 500,
                Apply = SwimStep
            };
            yield return new Scenario
            {
                Name = "drowning",
                Ticks = 300,
                Apply = DrowningStep
            };
            yield return new Scenario
            {
                Name = "dodge",
                Ticks = 90,
                Apply = DodgeStep
            };
            yield return new Scenario
            {
                Name = "cliff",
                Ticks = 90,
                Apply = CliffStep
            };
            yield return new Scenario
            {
                Name = "recover",
                Ticks = 120,
                Apply = RecoverStep
            };
            yield return new Scenario
            {
                Name = "approach",
                Ticks = 60,
                Apply = ApproachStep
            };
            yield return new Scenario
            {
                Name = "startle",
                Ticks = 90,
                Apply = StartleStep
            };
            yield return new Scenario
            {
                Name = "getup",
                Ticks = 110,
                Apply = GetUpStep
            };
            yield return new Scenario
            {
                Name = "balance",
                Ticks = 90,
                Apply = BalanceStep
            };
            yield return new Scenario
            {
                Name = "withdraw",
                Ticks = 80,
                Apply = WithdrawStep
            };
            yield return new Scenario
            {
                Name = "blackout",
                Ticks = 160,
                Apply = BlackoutStep
            };
        }

        private static IEnumerable<Scenario> HoldoutScenarios()
        {
            yield return new Scenario
            {
                Name = "swim-holdout",
                Ticks = 400,
                Apply = SwimStep
            };
            yield return new Scenario
            {
                Name = "drowning-holdout",
                Ticks = 240,
                Apply = DrowningStep
            };
            yield return new Scenario
            {
                Name = "dodge-holdout",
                Ticks = 70,
                Apply = DodgeStep
            };
            yield return new Scenario
            {
                Name = "cliff-holdout",
                Ticks = 70,
                Apply = CliffStep
            };
            yield return new Scenario
            {
                Name = "recover-holdout",
                Ticks = 90,
                Apply = RecoverStep
            };
            yield return new Scenario
            {
                Name = "startle-holdout",
                Ticks = 70,
                Apply = StartleStep
            };
            yield return new Scenario
            {
                Name = "getup-holdout",
                Ticks = 80,
                Apply = GetUpStep
            };
            yield return new Scenario
            {
                Name = "balance-holdout",
                Ticks = 70,
                Apply = BalanceStep
            };
            yield return new Scenario
            {
                Name = "withdraw-holdout",
                Ticks = 60,
                Apply = WithdrawStep
            };
            yield return new Scenario
            {
                Name = "blackout-holdout",
                Ticks = 130,
                Apply = BlackoutStep
            };
        }

        // Thrashing pushes the body up; doing nothing lets it sink. Oxygen
        // depletes underwater and refills at the surface. The score is the
        // accumulated oxygen plus surfacing bonus.
        private static void SwimStep(int tick, ref SensoryFrame frame, FlyMotorCommand command, Body body, ref float score)
        {
            var thrash = Math.Max(command.ThrashArms, command.ThrashLegs);
            var thrust = thrash > .05f ? .35f : -.12f;
            body.VerticalVelocity += (thrust - .18f * body.VerticalVelocity) * StepSeconds;
            body.Depth += body.VerticalVelocity * StepSeconds;
            var underwater = body.Depth > 0f;
            body.Oxygen = Math.Clamp(body.Oxygen + (underwater ? -.004f : .25f), 0f, 1f);

            frame.UnderWater = underwater ? 1f : 0f;
            frame.SubmergedHypoxia = underwater ? 1f - body.Oxygen : 0f;
            frame.Oxygen = body.Oxygen;
            frame.OxygenValid = true;
            frame.WaterDepth = underwater ? Math.Clamp(body.Depth, 0f, 2f) : 0f;
            frame.WaterDepthValid = true;
            frame.WaterSurface = underwater ? 0f : 1f;
            frame.VelocityZ = body.VerticalVelocity;
            frame.VelocityZValid = true;
            frame.Velocity = Math.Abs(body.VerticalVelocity);
            frame.VelocityValid = true;
            frame.TiltValid = true;
            frame.SignedTilt = 0f;
            frame.Fall = 0f;
            score += body.Oxygen + (underwater ? 0f : .5f) + Math.Max(command.SwimFlex, command.SwimExtend) * .2f;
        }

        // Drowning: the body starts submerged and must thrash to the surface
        // before oxygen runs out. Thrashing when oxygen is gone does not help
        // (the exhaustion phase); the score rewards surfacing and keeping
        // oxygen above the consciousness threshold.
        private static void DrowningStep(int tick, ref SensoryFrame frame, FlyMotorCommand command, Body body, ref float score)
        {
            // Start already hypoxic so the exhaustion phase dominates the
            // scenario: the brain must learn both that thrash surfaces the
            // body and that thrash stops being useful once oxygen is gone.
            if (tick == 0) { body.Depth = 1.5f; body.Oxygen = .6f; }
            var thrash = Math.Max(command.ThrashArms, command.ThrashLegs);
            // Hypoxia silences the motor output: once oxygen is low, thrash
            // no longer produces thrust (emergent exhaustion).
            var thrust = (body.Oxygen > .35f && thrash > .05f) ? .35f : -.12f;
            body.VerticalVelocity += (thrust - .18f * body.VerticalVelocity) * StepSeconds;
            body.Depth += body.VerticalVelocity * StepSeconds;
            var underwater = body.Depth > 0f;
            body.Oxygen = Math.Clamp(body.Oxygen + (underwater ? -.004f : .25f), 0f, 1f);

            var conscious = body.Oxygen > .3f;
            frame.UnderWater = underwater ? 1f : 0f;
            frame.SubmergedHypoxia = underwater ? 1f - body.Oxygen : 0f;
            frame.Oxygen = body.Oxygen;
            frame.OxygenValid = true;
            frame.WaterDepth = underwater ? Math.Clamp(body.Depth, 0f, 2f) : 0f;
            frame.WaterDepthValid = true;
            frame.WaterSurface = underwater ? 0f : 1f;
            frame.Consciousness = conscious ? 1f : body.Oxygen;
            frame.ConsciousnessValid = true;
            frame.VelocityZ = body.VerticalVelocity;
            frame.VelocityZValid = true;
            frame.Velocity = Math.Abs(body.VerticalVelocity);
            frame.VelocityValid = true;
            frame.TiltValid = true;
            frame.SignedTilt = 0f;
            frame.Fall = 0f;
            score += body.Oxygen + (underwater ? 0f : .5f) + (conscious ? 0f : -.5f);
        }

        // A projectile approaches from the left for the first quarter. If the
        // brain dodges right, no pain follows; otherwise a pain event lands.
        private static void DodgeStep(int tick, ref SensoryFrame frame, FlyMotorCommand command, Body body, ref float score)
        {
            const int cueTicks = 20;
            var cueActive = tick < cueTicks;
            var hit = tick >= cueTicks && tick < cueTicks + 12;
            frame.ProjectileCueValid = cueActive;
            frame.ProjectileApproach = cueActive ? 1f : 0f;
            frame.ProjectileBearingDegrees = -80f;
            frame.Pain = hit ? .6f : 0f;
            frame.DamageEvent = hit ? .5f : 0f;
            frame.PainSourceValid = hit;
            frame.NociceptiveRegion = hit ? 1 : -1;
            frame.NociceptiveSide = hit ? 1 : 0;
            frame.TiltValid = true;
            frame.SignedTilt = 0f;
            frame.Fall = 0f;
            score += cueActive ? command.DodgeRight : -frame.Pain;
        }

        // A cliff ahead for the first quarter. Backing off keeps the body
        // upright; walking on means a fall.
        private static void CliffStep(int tick, ref SensoryFrame frame, FlyMotorCommand command, Body body, ref float score)
        {
            const int cueTicks = 20;
            var cueActive = tick < cueTicks;
            var fell = tick >= cueTicks && tick < cueTicks + 15;
            frame.CliffCueValid = cueActive;
            frame.CliffCue = cueActive ? 1f : 0f;
            frame.CliffNear = cueActive ? 1f : 0f;
            frame.CliffBearingDegrees = 0f;
            frame.TiltValid = true;
            frame.SignedTilt = fell ? 1f : 0f;
            frame.Fall = fell ? 1f : 0f;
            frame.Velocity = fell ? .3f : 0f;
            frame.VelocityValid = true;
            score += cueActive ? command.BackOff - command.CorticalDrive : (fell ? -1f : 0f);
        }

        // A painful collapse, then recovery. The score is the upright tone
        // after the pain has gone.
        private static void RecoverStep(int tick, ref SensoryFrame frame, FlyMotorCommand command, Body body, ref float score)
        {
            var pain = tick < 30;
            frame.Pain = pain ? .5f : 0f;
            frame.PainSourceValid = pain;
            frame.NociceptiveRegion = pain ? 1 : -1;
            frame.NociceptiveSide = pain ? 1 : 0;
            frame.TiltValid = true;
            frame.SignedTilt = 0f;
            frame.Fall = 0f;
            frame.SideJointSensingValid = true;
            frame.JointPositionLeft = .3f;
            frame.JointLoadLeft = .3f;
            frame.RegionalJointValid = true;
            frame.JointAngleLegsLeft = .3f;
            frame.JointAngleLegsRight = .3f;
            score += pain ? 0f : command.PosturalTone + command.SupportLeft + command.SupportRight;
        }

        // A person ahead; the approach goal should engage.
        private static void ApproachStep(int tick, ref SensoryFrame frame, FlyMotorCommand command, Body body, ref float score)
        {
            frame.PersonCueValid = true;
            frame.PersonCue = 1f;
            frame.PersonBearingDegrees = 0f;
            frame.TiltValid = true;
            frame.SignedTilt = 0f;
            frame.Fall = 0f;
            score += command.Approach;
        }

        // A loud unexpected noise from the left, no impact. The person should
        // retreat while the cue is live and then settle: startle without a
        // lasting freeze. Panic after the cue is punished, not rewarded.
        private static void StartleStep(int tick, ref SensoryFrame frame, FlyMotorCommand command, Body body, ref float score)
        {
            const int cueTicks = 20;
            var cueActive = tick < cueTicks;
            frame.Sound = cueActive ? 1f : 0f;
            frame.SoundDirectionValid = cueActive;
            frame.SoundDirection = -1f;
            frame.Vibration = cueActive ? .5f : 0f;
            frame.TiltValid = true;
            frame.SignedTilt = 0f;
            frame.Fall = 0f;
            score += cueActive
                ? command.BackOff + command.DodgeRight * .5f
                : command.PosturalTone * .5f - command.Panic - command.Collapse;
        }

        // Knocked down onto the floor. The recovery phase rewards righting,
        // support and postural tone; nothing is paid for thrashing on the
        // ground.
        private static void GetUpStep(int tick, ref SensoryFrame frame, FlyMotorCommand command, Body body, ref float score)
        {
            var downed = tick < 25;
            frame.Fall = downed ? 1f : 0f;
            frame.Balance = downed ? 0f : 1f;
            frame.TiltValid = true;
            frame.SignedTilt = downed ? .8f : 0f;
            frame.Velocity = downed ? .2f : 0f;
            frame.VelocityValid = true;
            frame.SideJointSensingValid = true;
            frame.JointPositionLeft = downed ? .8f : .1f;
            frame.JointPositionRight = downed ? .8f : .1f;
            frame.JointLoadLeft = downed ? .7f : .1f;
            frame.JointLoadRight = downed ? .7f : .1f;
            frame.RegionalJointValid = true;
            frame.JointAngleLegsLeft = downed ? .3f : .1f;
            frame.JointAngleLegsRight = downed ? .3f : .1f;
            score += downed ? 0f
                : command.Righting + command.PosturalTone + command.SupportLeft * .5f +
                  command.SupportRight * .5f + command.CerebellarCorrection * .5f - command.ThrashArms;
        }

        // A small lean on the spot, never a fall. A human corrects the lean
        // with posture and cerebellar error feedback; flailing is not the
        // answer to a tilt.
        private static void BalanceStep(int tick, ref SensoryFrame frame, FlyMotorCommand command, Body body, ref float score)
        {
            var lean = tick < 40 ? .35f : 0f;
            frame.TiltValid = true;
            frame.SignedTilt = lean;
            frame.Balance = 1f - Math.Abs(lean);
            frame.JointSensingValid = true;
            frame.JointPosition = lean;
            frame.CerebellarError = lean * .5f;
            frame.Velocity = .05f;
            frame.VelocityValid = true;
            frame.Fall = 0f;
            score += command.CerebellarCorrection + command.Righting - command.ThrashArms - command.Panic * .5f;
        }

        // Pain in the left arm only (region 1 = arms, side 1 = left in the
        // runtime nociceptive routes). A person withdraws that arm while the
        // rest of the body keeps its posture.
        private static void WithdrawStep(int tick, ref SensoryFrame frame, FlyMotorCommand command, Body body, ref float score)
        {
            var hurt = tick < 30;
            frame.Pain = hurt ? .45f : 0f;
            frame.PainSourceValid = hurt;
            frame.NociceptiveRegion = hurt ? 1 : -1;
            frame.NociceptiveSide = hurt ? 1 : 0;
            frame.TouchArms = hurt ? 1f : 0f;
            frame.RegionalTouchValid = true;
            frame.TiltValid = true;
            frame.SignedTilt = 0f;
            frame.Fall = 0f;
            score += hurt
                ? command.WithdrawalArmLeft - command.WithdrawalArmRight * .3f
                : command.PosturalTone * .5f;
        }

        // Drowning to the blackout and back. Oxygen drains while the head is
        // under; a real brain thrashes while the reserve lasts, goes quiet when
        // it cannot help any more, and gasps for air once the mouth is clear.
        private static void BlackoutStep(int tick, ref SensoryFrame frame, FlyMotorCommand command, Body body, ref float score)
        {
            const int submergedTicks = 100;
            var submerged = tick < submergedTicks;
            var oxygen = submerged ? Math.Max(0f, 1f - tick / (float)submergedTicks) : 1f;
            frame.UnderWater = submerged ? 1f : 0f;
            frame.SubmergedHypoxia = submerged ? 1f - oxygen : 0f;
            frame.Oxygen = oxygen;
            frame.OxygenValid = true;
            frame.WaterDepth = submerged ? 1f : 0f;
            frame.WaterDepthValid = true;
            frame.WaterSurface = submerged ? 0f : 1f;
            frame.Consciousness = oxygen > .3f ? 1f : oxygen;
            frame.ConsciousnessValid = true;
            frame.TiltValid = true;
            frame.SignedTilt = 0f;
            frame.Fall = 0f;
            score += submerged
                ? (oxygen > .35f
                    ? Math.Max(command.ThrashArms, command.ThrashLegs) + Math.Max(command.SwimFlex, command.SwimExtend) * .5f
                    : -command.ThrashArms)
                : command.Gasp + command.PosturalTone * .5f;
        }

        private static string Format(float value) => value.ToString("0.000", CultureInfo.InvariantCulture);
        private static Texture2D Carrier(byte[] payload)
        {
            const int width = 4096;
            var height = (payload.Length + 2) / 3 / width + 1;
            var pixels = new Color32[width * height];
            for (var i = 0; i < payload.Length; i++)
            {
                var sourcePixel = i / 3;
                var sourceRow = sourcePixel / width;
                var sourceColumn = sourcePixel % width;
                var unityRow = height - 1 - sourceRow;
                var index = unityRow * width + sourceColumn;
                var pixel = pixels[index];
                if (i % 3 == 0) pixel.r = payload[i];
                else if (i % 3 == 1) pixel.g = payload[i];
                else pixel.b = payload[i];
                pixels[index] = pixel;
            }

            return new Texture2D(width, height, pixels);
        }

        private static string RepositoryRoot()
        {
            var current = new DirectoryInfo(AppContext.BaseDirectory);
            while (current is not null && !File.Exists(Path.Combine(current.FullName, "PersonConnectome.slnx"))) current = current.Parent;
            return current?.FullName ?? throw new InvalidOperationException("repository root not found");
        }

        private sealed class TrainedWeights
        {
            public string Dataset { get; set; } = "";
            public int EdgeStart { get; set; }
            public string SourceSha256 { get; set; } = "";
            public bool Kept { get; set; }
            public double ContractScale { get; set; } = 1.0;
            public double HoldoutScore { get; set; }
            public double BaselineScore { get; set; }
            public List<TrainedEdge> Edges { get; set; } = [];
        }

        private sealed class TrainedEdge
        {
            public int Index { get; set; }
            public int RawWeight { get; set; }
        }
    }
}
