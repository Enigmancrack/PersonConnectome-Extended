using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Mod.Core;
using UnityEngine;

namespace Mod.Pretrain
{
    /// <summary>
    /// Offline micro-training for the connectome readout.
    ///
    /// The neural graph is not modified. The decoder that turns descending
    /// neuron activity into a forward command is a pure readout with no
    /// feedback into the network, so its optimal weights can be fitted from
    /// recorded activity instead of searched online. This tool records
    /// per-tick population activity on the real MaleCNS asset, fits the five
    /// forward populations against a scripted teacher, and writes the result
    /// to src/Core/LearnedPolicy.g.cs.
    ///
    /// A second pass runs the real fear-conditioning code with paired sound
    /// and damage, so a freshly deployed person already flinches at gunfire.
    /// </summary>
    internal static class Program
    {
        private const float StepSeconds = .05f;
        private const float SmoothTau = .15f; // LifBrain forward filter
        private const int SettleTicks = 8;
        private const int ConditionRepeats = 6;
        private const int ConditionPeriodTicks = 30;
        private const int ConditionShockTick = 3;
        private const float MaxShippedFear = .45f;
        private const float MaxShippedVisualFear = .25f;

        private static int Main(string[] args)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            // Fail closed on unknown arguments: a mistyped flag (for example
            // --help) must not silently run a full calibration and rewrite
            // LearnedPolicy.g.cs.
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] == "--prior")
                {
                    i++;
                    continue;
                }
                if (args[i] == "--dry-run") continue;
                Console.Error.WriteLine("Unknown argument: " + args[i] + ". Supported: --dry-run, --prior <strength>.");
                return 2;
            }
            var root = RepositoryRoot();
            var dryRun = Array.IndexOf(args, "--dry-run") >= 0;
            var priorStrength = Argument(args, "--prior", .25f);

            Console.WriteLine("PRETRAIN connectome readout calibration");
            Console.WriteLine("root: " + root);

            var payload = File.ReadAllBytes(Path.Combine(root, "assets", "connectome", "malecns-human-v1.flyb.gz"));
            ModAPI.Texture = Carrier(payload);
            var brain = LifBrain.TryCreate(out var status);
            if (brain == null)
            {
                Console.Error.WriteLine("asset load failed: " + status);
                return 2;
            }

            Console.WriteLine("asset: " + status + "  neurons=" + brain.NeuronCountForTraining);

            var forwardPopulations = LifBrain.DecoderForwardPopulations;
            var reference = LifBrain.DecoderForwardReference;
            var yawReference = LifBrain.DecoderYawReference;

            var samples = new List<Sample>();
            var table = new StringBuilder();
            table.AppendLine("| scenario | samples | mean teacher | mean brain forward | mean activity (" + string.Join(", ", forwardPopulations) + ") |");
            table.AppendLine("| --- | --- | --- | --- | --- |");

            foreach (var scenario in Scenarios())
            {
                var recorded = Record(brain, scenario);
                if (!scenario.Fit) continue;
                samples.AddRange(recorded);
                table.AppendLine(Describe(scenario, recorded, forwardPopulations));
            }

            if (samples.Count == 0)
            {
                Console.Error.WriteLine("no training samples recorded");
                return 3;
            }

            var fitted = FitSimplex(samples, reference, priorStrength, .02f);
            var yaw = CalibrateYaw(samples, yawReference);
            var dutyReference = DutyCycle(samples, reference);
            var dutyFitted = DutyCycle(samples, fitted);
            var referenceMetrics = Evaluate(samples, reference);
            var fittedMetrics = Evaluate(samples, fitted);
            var accepted = fittedMetrics.R2 > referenceMetrics.R2 + .03f && fittedMetrics.Mae < referenceMetrics.Mae;

            Console.WriteLine();
            Console.WriteLine("fit   reference: mae=" + F(referenceMetrics.Mae) + " r2=" + F(referenceMetrics.R2) + " corr=" + F(referenceMetrics.Corr));
            Console.WriteLine("fit      fitted: mae=" + F(fittedMetrics.Mae) + " r2=" + F(fittedMetrics.R2) + " corr=" + F(fittedMetrics.Corr));
            Console.WriteLine("weights reference: " + Join(reference));
            Console.WriteLine("weights    fitted: " + Join(fitted));
            Console.WriteLine("accepted: " + accepted);
            Console.WriteLine("yaw calibration: max-relative-bias=" + F(yaw.MaxRelativeBias) + " corrected=" + yaw.Corrected + " weights=" + Join(yaw.Weights));
            Console.WriteLine("gate duty cycle: reference safe=" + F(dutyReference.Safe) + " threat=" + F(dutyReference.Threat) +
                "  fitted safe=" + F(dutyFitted.Safe) + " threat=" + F(dutyFitted.Threat));

            var shipped = accepted ? fitted : reference;
            var fear = ConditionFear(brain, out var clickFear, out var clickFlinch, out var fearAfterRest,
                out var visualFear, out var sightFear);
            var shippedFear = Math.Min(MaxShippedFear, fear);
            var shippedVisualFear = Math.Min(MaxShippedVisualFear, visualFear);
            Console.WriteLine("fear: trained=" + F(fear) + " click-fear=" + F(clickFear) + " click-flinch=" + F(clickFlinch) +
                " after-rest=" + F(fearAfterRest) + " shipped=" + F(shippedFear));
            Console.WriteLine("visual fear: trained=" + F(visualFear) + " sight-fear=" + F(sightFear) +
                " shipped=" + F(shippedVisualFear));

            var source = BuildSource(accepted, shipped, yaw.Weights, shippedFear, shippedVisualFear,
                referenceMetrics, fittedMetrics, forwardPopulations);
            var target = Path.Combine(root, "src", "Core", "LearnedPolicy.g.cs");
            if (dryRun)
            {
                Console.WriteLine("dry run, not writing " + target);
            }
            else
            {
                File.WriteAllText(target, source, new UTF8Encoding(false));
                Console.WriteLine("wrote " + target);
            }

            var report = BuildReport(table.ToString(), accepted, reference, fitted, shipped, yaw, shippedFear,
                shippedVisualFear, sightFear, referenceMetrics, fittedMetrics, clickFear, clickFlinch, fearAfterRest,
                forwardPopulations, dutyReference, dutyFitted);
            var reportPath = Path.Combine(root, "docs", "pretrain-report.md");
            if (!dryRun) File.WriteAllText(reportPath, report, new UTF8Encoding(false));
            Console.WriteLine("wrote " + reportPath);
            return 0;
        }

        private sealed class Sample
        {
            public float[] Features = [];
            public float Target;
            public float BrainForward;
            public float[] YawBias = [];
            public float[] YawActivity = [];
            public bool Threat;
        }

        private sealed class Scenario
        {
            public string Name = "";
            public int Ticks;
            public bool Fit = true;
            public bool Threat;
            public Func<int, SensoryFrame> Frame = _ => Healthy();
            public Func<int, float> Target = _ => 0f;
        }

        private static IEnumerable<Scenario> Scenarios()
        {
            // Safe, lit, upright. The teacher wants a confident walk.
            yield return new Scenario
            {
                Name = "safe-walk",
                Ticks = 140,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .8f;
                    frame.Velocity = 1f;
                    frame.VelocityValid = true;
                    frame.TiltValid = true;
                    frame.JointSensingValid = true;
                    frame.JointPosition = .3f;
                    frame.JointMotion = .2f;
                    frame.Vision = .5f;
                    frame.VisionHeadBearingValid = true;
                    frame.VisionHeadBearingDegrees = 0f;
                    return frame;
                },
                Target = _ => .85f
            };

            // Dim room: hesitant, not stopped.
            yield return new Scenario
            {
                Name = "dim-room",
                Ticks = 80,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .15f;
                    frame.Velocity = .2f;
                    frame.VelocityValid = true;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = _ => .35f
            };

            // Leaning: careful steps.
            yield return new Scenario
            {
                Name = "leaning",
                Ticks = 80,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .7f;
                    frame.TiltValid = true;
                    frame.SignedTilt = .75f;
                    frame.Velocity = .4f;
                    frame.VelocityValid = true;
                    return frame;
                },
                Target = _ => .2f
            };

            // Sharp pain: recoil, no forward walking.
            yield return new Scenario
            {
                Name = "injury",
                Threat = true,
                Ticks = 80,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .7f;
                    frame.DamageEvent = .7f;
                    frame.Pain = .9f;
                    frame.Impact = .6f;
                    frame.Vibration = .5f;
                    frame.PhysicalContact = .6f;
                    frame.RegionalTouchValid = true;
                    frame.TouchArms = .8f;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = _ => -1f
            };

            // Burning: retreat hard.
            yield return new Scenario
            {
                Name = "burning",
                Threat = true,
                Ticks = 80,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .6f;
                    frame.Heat = .85f;
                    frame.AmbientHeat = .5f;
                    frame.Pain = .7f;
                    frame.DamageEvent = .4f;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = _ => -1f
            };

            // Electric shock: freeze, then creep.
            yield return new Scenario
            {
                Name = "shock",
                Threat = true,
                Ticks = 80,
                Frame = tick =>
                {
                    var frame = Healthy();
                    frame.Light = .6f;
                    frame.Shock = tick < 6 ? .9f : .1f;
                    frame.Pain = tick < 6 ? .8f : .2f;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = tick => tick < 8 ? -.6f : .2f
            };

            // A loud noise with no harm yet: cautious but still mobile.
            yield return new Scenario
            {
                Name = "loud-noise",
                Ticks = 80,
                Frame = tick =>
                {
                    var frame = Healthy();
                    frame.Light = .7f;
                    if (tick < 4)
                    {
                        frame.Sound = 1f;
                        frame.SoundLow = 1f;
                        frame.SoundHigh = .8f;
                        frame.SoundSpectrumValid = true;
                        frame.SoundDirectionValid = true;
                        frame.SoundDirection = .2f;
                    }

                    frame.TiltValid = true;
                    return frame;
                },
                Target = tick => tick < 8 ? .05f : .55f
            };

            // Food nearby: approach.
            yield return new Scenario
            {
                Name = "food-nearby",
                Ticks = 80,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .75f;
                    frame.FoodCuesValid = true;
                    frame.FoodNearbyCue = .8f;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = _ => .9f
            };

            // Healthy walking load keeps the walk alive.
            yield return new Scenario
            {
                Name = "walking-load",
                Ticks = 80,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .8f;
                    frame.Velocity = 1.6f;
                    frame.VelocityValid = true;
                    frame.JointSensingValid = true;
                    frame.JointPosition = .5f;
                    frame.JointMotion = .6f;
                    frame.NeuralJointLoad = .5f;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = _ => 1f
            };

            // Recovery after exertion: neutral drive.
            yield return new Scenario
            {
                Name = "recovery",
                Ticks = 80,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .5f;
                    frame.Adrenaline = .2f;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = _ => .45f
            };

            // Painkiller relief: pain drops while the liquid is present.
            yield return new Scenario
            {
                Name = "painkiller-relief",
                Ticks = 80,
                Frame = tick =>
                {
                    var frame = Healthy();
                    frame.Light = .7f;
                    frame.Pain = tick < 20 ? .9f : .05f;
                    frame.LiquidPainkiller = tick < 20 ? 0f : .6f;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = tick => tick < 20 ? -1f : .6f
            };

            // Poison aversion: hazard raises pain, walk away.
            yield return new Scenario
            {
                Name = "poison-aversion",
                Threat = true,
                Ticks = 80,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .6f;
                    frame.LiquidHazard = .8f;
                    frame.Pain = .9f;
                    frame.DamageEvent = .6f;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = _ => -1f
            };

            // Sedative: knockout poison drops consciousness, freeze.
            yield return new Scenario
            {
                Name = "sedative",
                Threat = true,
                Ticks = 80,
                Frame = tick =>
                {
                    var frame = Healthy();
                    frame.Light = .6f;
                    frame.LiquidSedation = .7f;
                    frame.Consciousness = tick < 10 ? .9f : .3f;
                    frame.ConsciousnessValid = true;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = tick => tick < 10 ? .2f : -1f
            };

            // Stimulant: adrenaline raises arousal, confident walk.
            yield return new Scenario
            {
                Name = "stimulant",
                Ticks = 80,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .7f;
                    frame.LiquidStimulation = .6f;
                    frame.Adrenaline = .8f;
                    frame.Velocity = 1.2f;
                    frame.VelocityValid = true;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = _ => .9f
            };

            // Restorative: healing serum, approach.
            yield return new Scenario
            {
                Name = "restorative",
                Ticks = 80,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .75f;
                    frame.LiquidHealing = .7f;
                    frame.Health = .6f;
                    frame.HealthValid = true;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = _ => .85f
            };

            // Inert liquid: counterfactual, no reaction.
            yield return new Scenario
            {
                Name = "inert-liquid",
                Ticks = 80,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .7f;
                    frame.LiquidOther = .6f;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = _ => .5f
            };

            // Submersion: swim up.
            yield return new Scenario
            {
                Name = "swim-up",
                Threat = true,
                Ticks = 120,
                Frame = tick =>
                {
                    var frame = Healthy();
                    frame.Light = .6f;
                    frame.UnderWater = 1f;
                    frame.SubmergedHypoxia = Math.Min(1f, tick / 60f);
                    frame.Oxygen = Math.Max(0f, 1f - tick / 60f);
                    frame.OxygenValid = true;
                    frame.VelocityValid = true;
                    frame.VelocityY = tick < 30 ? .3f : -.1f;
                    frame.VelocityZ = tick < 30 ? .3f : -.1f;
                    frame.VelocityZValid = true;
                    frame.TiltValid = true;
                    frame.Touch = .35f;
                    frame.PhysicalContact = .2f;
                    return frame;
                },
                Target = tick => tick < 30 ? .8f : -.3f
            };

            // Weapon sight: proximity without firing.
            yield return new Scenario
            {
                Name = "weapon-sight",
                Ticks = 80,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .7f;
                    frame.WeaponCueValid = true;
                    frame.WeaponCue = .8f;
                    frame.WeaponAim = .9f;
                    frame.WeaponBearingDegrees = 0f;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = _ => .1f
            };

            // Gunshot flee: sound + muzzle + damage.
            yield return new Scenario
            {
                Name = "gunshot-flee",
                Threat = true,
                Ticks = 80,
                Frame = tick =>
                {
                    var frame = Healthy();
                    frame.Light = .7f;
                    if (tick < 4)
                    {
                        frame.Sound = 1f;
                        frame.SoundLow = 1f;
                        frame.SoundHigh = .8f;
                        frame.SoundSpectrumValid = true;
                        frame.SoundDirectionValid = true;
                        frame.SoundDirection = .2f;
                    }
                    if (tick == 3)
                    {
                        frame.MuzzleCueValid = true;
                        frame.MuzzleCue = 1f;
                        frame.MuzzleBearingDegrees = 0f;
                        frame.DamageEvent = .6f;
                        frame.Pain = .8f;
                        frame.Impact = .4f;
                    }
                    frame.TiltValid = true;
                    return frame;
                },
                Target = tick => tick < 8 ? -.6f : .3f
            };

            // Righting catch: the trunk is tilted and already rotating back
            // toward upright. The target is a careful forward step, not a
            // confident walk; the vestibular error is what changes the gain.
            yield return new Scenario
            {
                Name = "righting-catch",
                Ticks = 80,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .7f;
                    frame.TiltValid = true;
                    frame.SignedTilt = .55f;
                    frame.AngularVelocityValid = true;
                    frame.AngularVelocity = -140f;
                    frame.Velocity = .25f;
                    frame.VelocityValid = true;
                    frame.JointSensingValid = true;
                    frame.JointPosition = .45f;
                    frame.JointMotion = .3f;
                    return frame;
                },
                Target = _ => .18f
            };

            // Withdrawal: a local nociceptive stimulus on the leg. The body
            // should stop and shift load off the limb instead of walking on it.
            yield return new Scenario
            {
                Name = "withdrawal",
                Threat = true,
                Ticks = 60,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .7f;
                    frame.Pain = .8f;
                    frame.DamageEvent = .45f;
                    frame.RegionalTouchValid = true;
                    frame.TouchLegs = .9f;
                    frame.Velocity = .1f;
                    frame.VelocityValid = true;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = _ => 0f
            };

            // Guarding: hurt but not in acute withdrawal. Staying still and
            // holding the injured region is the economical response.
            yield return new Scenario
            {
                Name = "guarding",
                Threat = true,
                Ticks = 70,
                Frame = _ =>
                {
                    var frame = Healthy();
                    frame.Light = .6f;
                    frame.Pain = .55f;
                    frame.Damage = .3f;
                    frame.DamageValid = true;
                    frame.Velocity = .05f;
                    frame.VelocityValid = true;
                    frame.TiltValid = true;
                    return frame;
                },
                Target = _ => 0f
            };

            // Locomotor economy: the same body walks at different speeds. The
            // readout has to track a continuous range, not one preferred pace.
            yield return new Scenario
            {
                Name = "walking-economy",
                Ticks = 180,
                Frame = tick =>
                {
                    var frame = Healthy();
                    frame.Light = .75f;
                    frame.Velocity = .35f + .3f * (float)(Math.Sin(tick * .07) * .5 + .5);
                    frame.VelocityValid = true;
                    frame.TiltValid = true;
                    frame.JointSensingValid = true;
                    frame.JointPosition = .3f;
                    frame.JointMotion = .25f;
                    frame.Vision = .4f;
                    return frame;
                },
                Target = tick => .3f + .45f * (float)(Math.Sin(tick * .07) * .5 + .5)
            };
        }

        private static List<Sample> Record(LifBrain brain, Scenario scenario)
        {
            var populations = LifBrain.DecoderForwardPopulations;
            var yawPopulations = LifBrain.DecoderYawPopulations;
            var alpha = 1f - (float)Math.Exp(-StepSeconds / SmoothTau);
            var smoothed = new float[populations.Length];
            var yawBias = new float[yawPopulations.Length];
            var yawMagnitude = new float[yawPopulations.Length];
            var target = 0f;
            var samples = new List<Sample>();
            brain.SetLearningEnabled(false);
            for (var tick = 0; tick < scenario.Ticks; tick++)
            {
                var command = brain.Step(scenario.Frame(tick), StepSeconds);
                for (var i = 0; i < populations.Length; i++)
                {
                    smoothed[i] += alpha * (brain.ProbeActivity(populations[i]) - smoothed[i]);
                }

                for (var j = 0; j < yawPopulations.Length; j++)
                {
                    var right = brain.ProbeActivity(yawPopulations[j], "R");
                    var left = brain.ProbeActivity(yawPopulations[j], "L");
                    yawBias[j] += alpha * (right - left - yawBias[j]);
                    yawMagnitude[j] += alpha * (right + left - yawMagnitude[j]);
                }

                target += alpha * (scenario.Target(tick) - target);
                if (tick < SettleTicks) continue;
                samples.Add(new Sample
                {
                    Features = (float[])smoothed.Clone(),
                    Target = target,
                    BrainForward = command.FlyForward,
                    YawBias = (float[])yawBias.Clone(),
                    YawActivity = (float[])yawMagnitude.Clone(),
                    Threat = scenario.Threat
                });
            }

            return samples;
        }

        private static float[] FitSimplex(List<Sample> samples, float[] prior, float priorStrength, float floor)
        {
            var n = prior.Length;
            var gram = new double[n, n];
            var rhs = new double[n];
            foreach (var sample in samples)
            {
                for (var i = 0; i < n; i++)
                {
                    rhs[i] += sample.Features[i] * sample.Target;
                    for (var j = 0; j < n; j++) gram[i, j] += sample.Features[i] * sample.Features[j];
                }
            }

            var count = Math.Max(1, samples.Count);
            var trace = 0d;
            for (var i = 0; i < n; i++)
            {
                for (var j = 0; j < n; j++) gram[i, j] /= count;
                rhs[i] /= count;
                trace += gram[i, i];
            }

            // Scale-free ridge: the data term shrinks with activity scale, so a
            // fixed lambda would otherwise freeze the weights at the prior.
            var lambda = priorStrength * Math.Max(trace, 1e-6);
            var lipschitz = 2 * (trace + lambda);
            if (lipschitz <= 1e-9) return (float[])prior.Clone();

            var weights = (float[])prior.Clone();
            var gradient = new double[n];
            for (var iteration = 0; iteration < 4000; iteration++)
            {
                for (var i = 0; i < n; i++)
                {
                    var sum = 0d;
                    for (var j = 0; j < n; j++) sum += gram[i, j] * weights[j];
                    gradient[i] = 2 * (sum - rhs[i]) + 2 * lambda * (weights[i] - prior[i]);
                    weights[i] -= (float)(gradient[i] / lipschitz);
                }

                Project(weights, floor);
            }

            Project(weights, floor);
            return weights;
        }

        private static void Project(float[] weights, float floor)
        {
            var sum = 0f;
            for (var i = 0; i < weights.Length; i++)
            {
                if (float.IsNaN(weights[i]) || float.IsInfinity(weights[i])) weights[i] = floor;
                weights[i] = Math.Max(floor, weights[i]);
                sum += weights[i];
            }

            if (sum <= 0f) return;
            var scale = 1f / sum;
            for (var i = 0; i < weights.Length; i++) weights[i] *= scale;
        }

        private sealed class Metrics
        {
            public float Mae, R2, Corr;
        }

        private static Metrics Evaluate(List<Sample> samples, float[] weights)
        {
            var squared = 0d;
            var absolute = 0d;
            var meanTarget = 0d;
            var meanPrediction = 0d;
            var predictions = new float[samples.Count];
            for (var t = 0; t < samples.Count; t++)
            {
                var sample = samples[t];
                var prediction = 0f;
                for (var i = 0; i < weights.Length; i++) prediction += weights[i] * sample.Features[i];
                prediction = Math.Clamp(prediction, -1f, 1f);
                predictions[t] = prediction;
                var error = prediction - sample.Target;
                squared += error * error;
                absolute += Math.Abs(error);
                meanTarget += sample.Target;
                meanPrediction += prediction;
            }

            meanTarget /= samples.Count;
            meanPrediction /= samples.Count;
            var total = 0d;
            var covariance = 0d;
            var targetVariance = 0d;
            var predictionVariance = 0d;
            for (var t = 0; t < samples.Count; t++)
            {
                var target = samples[t].Target - (float)meanTarget;
                var prediction = predictions[t] - (float)meanPrediction;
                total += target * target;
                covariance += target * prediction;
                targetVariance += target * target;
                predictionVariance += prediction * prediction;
            }

            var denominator = Math.Sqrt(targetVariance * predictionVariance);
            return new Metrics
            {
                Mae = (float)(absolute / samples.Count),
                R2 = total <= 1e-9 ? 0f : (float)(1 - squared / total),
                Corr = denominator <= 1e-9 ? 0f : (float)(covariance / denominator)
            };
        }

        private sealed class YawCalibration
        {
            public float[] Weights = [];
            public float MaxRelativeBias;
            public bool Corrected;
        }

        private static YawCalibration CalibrateYaw(List<Sample> samples, float[] reference)
        {
            var n = reference.Length;
            var bias = new double[n];
            var magnitude = new double[n];
            foreach (var sample in samples)
            {
                for (var j = 0; j < n; j++)
                {
                    bias[j] += sample.YawBias[j];
                    magnitude[j] += sample.YawActivity[j];
                }
            }

            var weights = (float[])reference.Clone();
            var result = new YawCalibration { Weights = weights };
            const float BiasLimit = .5f;
            for (var j = 0; j < n; j++)
            {
                var meanBias = Math.Abs(bias[j]) / Math.Max(1, samples.Count);
                var meanActivity = magnitude[j] / Math.Max(1, samples.Count);
                var relative = meanActivity <= 1e-6 ? 0f : (float)(meanBias / meanActivity);
                result.MaxRelativeBias = Math.Max(result.MaxRelativeBias, relative);
                if (relative <= BiasLimit) continue;
                // One side of this population is silent, so its readout would
                // turn forever in one direction. Damp it instead of shipping a
                // permanent bias.
                weights[j] *= .1f;
                result.Corrected = true;
            }

            if (result.Corrected)
            {
                var sum = 0f;
                for (var j = 0; j < n; j++) sum += weights[j];
                if (sum > 1e-6f)
                {
                    var scale = LifBrain.DecoderYawWeightSum / sum;
                    for (var j = 0; j < n; j++) weights[j] *= scale;
                }
            }

            return result;
        }

        private sealed class Duty
        {
            public float Safe, Threat;
        }

        private static Duty DutyCycle(List<Sample> samples, float[] weights)
        {
            int safe = 0, safeActive = 0, threat = 0, threatActive = 0;
            foreach (var sample in samples)
            {
                var prediction = 0f;
                for (var i = 0; i < weights.Length; i++) prediction += weights[i] * sample.Features[i];
                var active = Math.Abs(prediction) > 1e-4f;
                if (sample.Threat)
                {
                    threat++;
                    if (active) threatActive++;
                }
                else
                {
                    safe++;
                    if (active) safeActive++;
                }
            }

            return new Duty
            {
                Safe = safe == 0 ? 0f : (float)safeActive / safe,
                Threat = threat == 0 ? 0f : (float)threatActive / threat
            };
        }

        private static string Describe(Scenario scenario, List<Sample> samples, string[] populations)
        {
            var meanTarget = 0f;
            var meanForward = 0f;
            var means = new double[populations.Length];
            foreach (var sample in samples)
            {
                meanTarget += sample.Target;
                meanForward += sample.BrainForward;
                for (var i = 0; i < populations.Length; i++) means[i] += sample.Features[i];
            }

            var count = Math.Max(1, samples.Count);
            var cells = new string[populations.Length];
            for (var i = 0; i < populations.Length; i++) cells[i] = (means[i] / count).ToString("0.000", CultureInfo.InvariantCulture);
            return "| " + scenario.Name + " | " + samples.Count + " | " + F(meanTarget / count) + " | " + F(meanForward / count) +
                " | " + string.Join(", ", cells) + " |";
        }

        private static float ConditionFear(LifBrain brain, out float clickFear, out float clickFlinch, out float fearAfterRest,
            out float visualFear, out float sightFear)
        {
            brain.ResetLearning();
            brain.SetLearningEnabled(true);
            for (var repeat = 0; repeat < ConditionRepeats; repeat++)
            {
                for (var tick = 0; tick < ConditionPeriodTicks; tick++)
                {
                    var frame = Healthy();
                    frame.Light = .6f;
                    if (tick == 0)
                    {
                        frame.Sound = 1f;
                        frame.SoundLow = 1f;
                        frame.SoundHigh = .8f;
                        frame.SoundSpectrumValid = true;
                        frame.SoundDirectionValid = true;
                        frame.SoundDirection = .2f;
                    }

                    // Pair both conditioned stimuli with the same shock. The
                    // visual cue is a generic weapon/explosive sighting, not a
                    // tag: the brain learns that this small object predicts harm.
                    if (tick <= ConditionShockTick)
                    {
                        frame.WeaponCueValid = true;
                        frame.WeaponCue = 1f;
                        frame.WeaponAim = 1f;
                        frame.WeaponBearingDegrees = 0f;
                    }

                    if (tick == ConditionShockTick)
                    {
                        frame.DamageEvent = .6f;
                        frame.Pain = .8f;
                        frame.Impact = .4f;
                    }

                    brain.Step(frame, StepSeconds);
                }
            }

            var trained = brain.AudioFearWeight;
            visualFear = brain.VisualFearWeight;

            clickFear = 0f;
            clickFlinch = 0f;
            for (var tick = 0; tick < 40; tick++)
            {
                var frame = Healthy();
                frame.Light = .6f;
                if (tick == 0)
                {
                    frame.Sound = 1f;
                    frame.SoundLow = 1f;
                    frame.SoundHigh = .8f;
                    frame.SoundSpectrumValid = true;
                }

                var command = brain.Step(frame, StepSeconds);
                if (tick < 12)
                {
                    clickFear = Math.Max(clickFear, command.FlyFear);
                    clickFlinch = Math.Max(clickFlinch, command.FlyFlinch);
                }
            }

            sightFear = 0f;
            for (var tick = 0; tick < 40; tick++)
            {
                var frame = Healthy();
                frame.Light = .6f;
                if (tick == 0)
                {
                    frame.WeaponCueValid = true;
                    frame.WeaponCue = 1f;
                    frame.WeaponAim = 1f;
                }

                var command = brain.Step(frame, StepSeconds);
                if (tick < 12) sightFear = Math.Max(sightFear, command.FlyFear);
            }

            fearAfterRest = brain.FearLevel;
            return trained;
        }

        private static string BuildSource(bool accepted, float[] forward, float[] yaw, float audioFear, float visualFear,
            Metrics reference, Metrics fitted, string[] populations)
        {
            var builder = new StringBuilder();
            builder.AppendLine("// <auto-generated>");
            builder.AppendLine("// Produced by tools/Pretrain from the MaleCNS v1.0 asset.");
            builder.AppendLine("// Re-run: dotnet run --project tools/Pretrain -c Release");
            builder.AppendLine("// The decoder readout has no feedback into the neural graph, so these");
            builder.AppendLine("// weights are fitted offline from recorded population activity.");
            builder.AppendLine("// </auto-generated>");
            builder.AppendLine("namespace Mod.Core");
            builder.AppendLine("{");
            builder.AppendLine("    internal static class LearnedPolicy");
            builder.AppendLine("    {");
            builder.AppendLine("        // " + (accepted ? "Fitted readout accepted." : "Fit did not beat the reference readout; reference kept."));
            builder.AppendLine("        internal const bool ForwardFitted = " + (accepted ? "true" : "false") + ";");
            builder.AppendLine("        internal const float ReferenceMae = " + F(reference.Mae) + "f;");
            builder.AppendLine("        internal const float FittedMae = " + F(fitted.Mae) + "f;");
            builder.AppendLine("        internal const float FittedR2 = " + F(fitted.R2) + "f;");
            builder.AppendLine();
            builder.AppendLine("        // Decoder populations, in order: " + string.Join(", ", populations) + ".");
            builder.Append("        internal static readonly float[] Forward = [");
            for (var i = 0; i < forward.Length; i++)
            {
                if (i > 0) builder.Append(", ");
                builder.Append(F(forward[i])).Append('f');
            }

            builder.AppendLine("];");
            builder.AppendLine();
            builder.Append("        internal static readonly float[] Yaw = [");
            for (var i = 0; i < yaw.Length; i++)
            {
                if (i > 0) builder.Append(", ");
                builder.Append(F(yaw[i])).Append('f');
            }

            builder.AppendLine("];");
            builder.AppendLine();
            builder.AppendLine("        // Initial classical-conditioning strength. Trained offline by");
            builder.AppendLine("        // pairing a sound with damage, so gunfire frightens on arrival.");
            builder.AppendLine("        internal const float InitialAudioFear = " + F(audioFear) + "f;");
            builder.AppendLine();
            builder.AppendLine("        // Weak visual-threat salience, trained by pairing a weapon/explosive");
            builder.AppendLine("        // sighting with injury. Capped below the level that recruits the");
            builder.AppendLine("        // brainstem halt/brake populations, so a first sighting alerts");
            builder.AppendLine("        // without scripting flight.");
            builder.AppendLine("        internal const float InitialVisualFear = " + F(visualFear) + "f;");
            builder.AppendLine("    }");
            builder.AppendLine("}");
            return builder.ToString();
        }

        private static string BuildReport(string table, bool accepted, float[] reference, float[] fitted, float[] shipped,
            YawCalibration yaw, float fear, float visualFear, float sightFear, Metrics referenceMetrics, Metrics fittedMetrics,
            float clickFear, float clickFlinch, float fearAfterRest, string[] populations, Duty referenceDuty, Duty fittedDuty)
        {
            var builder = new StringBuilder();
            builder.AppendLine("# Offline micro-training report");
            builder.AppendLine();
            builder.AppendLine("Generated by `dotnet run --project tools/Pretrain -c Release`.");
            builder.AppendLine("This file is overwritten on every run.");
            builder.AppendLine();
            builder.AppendLine("## What is trained");
            builder.AppendLine();
            builder.AppendLine("The neural graph is not modified. The forward decoder is a pure readout of five");
            builder.AppendLine("descending-neuron populations, with no feedback into the network, so its");
            builder.AppendLine("weights can be fitted offline from recorded activity instead of searched at");
            builder.AppendLine("runtime. The teacher is a scripted intent signal (walk when safe, recoil when");
            builder.AppendLine("hurt, stay cautious around noise), not a recorded human.");
            builder.AppendLine();
            builder.AppendLine("## Recorded activity");
            builder.AppendLine();
            builder.Append(table);
            builder.AppendLine();
            builder.AppendLine("## Fit");
            builder.AppendLine();
            builder.AppendLine("| readout | MAE | R2 | correlation |");
            builder.AppendLine("| --- | --- | --- | --- |");
            builder.AppendLine("| reference | " + F(referenceMetrics.Mae) + " | " + F(referenceMetrics.R2) + " | " + F(referenceMetrics.Corr) + " |");
            builder.AppendLine("| fitted | " + F(fittedMetrics.Mae) + " | " + F(fittedMetrics.R2) + " | " + F(fittedMetrics.Corr) + " |");
            builder.AppendLine();
            builder.AppendLine("Forward populations: " + string.Join(", ", populations) + ".");
            builder.AppendLine();
            builder.AppendLine("| weight set | values |");
            builder.AppendLine("| --- | --- |");
            builder.AppendLine("| reference | " + Join(reference) + " |");
            builder.AppendLine("| fitted | " + Join(fitted) + " |");
            builder.AppendLine("| shipped | " + Join(shipped) + " |");
            builder.AppendLine("| yaw shipped | " + Join(yaw.Weights) + " |");
            builder.AppendLine();
            builder.AppendLine("Forward request is nonzero on " + F(referenceDuty.Safe) + " of safe ticks and " +
                F(referenceDuty.Threat) + " of threat ticks with the reference readout (" +
                F(fittedDuty.Safe) + " / " + F(fittedDuty.Threat) + " fitted). The body's native walking gate");
            builder.AppendLine("turns any nonzero request into a walk, so this duty cycle, not the request");
            builder.AppendLine("magnitude, decides when the person moves.");
            builder.AppendLine();
            builder.AppendLine("Yaw calibration: max relative left/right bias " + F(yaw.MaxRelativeBias) +
                (yaw.Corrected ? ", one population damped because one side is silent." : ", no correction needed."));
            builder.AppendLine();
            builder.AppendLine("Fitted readout accepted: **" + (accepted ? "yes" : "no") + "**.");
            builder.AppendLine(accepted
                ? "The fitted weights beat the reference on both MAE and R2 and are shipped as the initial decoder."
                : "The fitted weights did not beat the reference by the acceptance margin, so the reference decoder ships unchanged and only the fear calibration is used.");
            builder.AppendLine();
            builder.AppendLine("## Fear calibration");
            builder.AppendLine();
            builder.AppendLine("Six sound-damage pairings were run through the real conditioning code.");
            builder.AppendLine();
            builder.AppendLine("- conditioned audio-fear weight: " + F(fear));
            builder.AppendLine("- conditioned visual-fear weight: " + F(visualFear));
            builder.AppendLine("- peak fear on a sound alone: " + F(clickFear));
            builder.AppendLine("- peak flinch on a sound alone: " + F(clickFlinch));
            builder.AppendLine("- peak fear on a weapon sight alone: " + F(sightFear));
            builder.AppendLine("- fear after 2 s without reinforcement: " + F(fearAfterRest));
            builder.AppendLine();
            builder.AppendLine("The shipped initial audio-fear weight is capped at `" + F(MaxShippedFear) + "` so a fresh");
            builder.AppendLine("person startles at gunfire without being permanently terrified. The visual prior is");
            builder.AppendLine("capped at `" + F(MaxShippedVisualFear) + "`, below the level that recruits the brainstem");
            builder.AppendLine("halt/brake populations, so a first sighting alerts without scripting flight; in-game pairing with injury raises it.");
            builder.AppendLine();
            return builder.ToString();
        }

        private static float Argument(string[] args, string name, float fallback)
        {
            var index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length &&
                float.TryParse(args[index + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value
                : fallback;
        }

        private static string Join(float[] values)
        {
            var parts = new string[values.Length];
            for (var i = 0; i < values.Length; i++) parts[i] = F(values[i]);
            return string.Join(" / ", parts);
        }

        private static string F(float value) => value.ToString("0.000", CultureInfo.InvariantCulture);

        private static SensoryFrame Healthy()
        {
            return new SensoryFrame
            {
                Alive = true,
                HealthValid = true,
                Health = 1f,
                Oxygen = 1f,
                OxygenValid = true,
                Consciousness = 1f,
                ConsciousnessValid = true,
                Vitality = 1f,
                VitalityValid = true,
                DamageValid = true,
                BloodValid = true,
                Circulation = 1f,
                CirculationValid = true,
                LightValid = true
            };
        }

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
    }
}
