using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Mod.Core;
using UnityEngine;

namespace Mod.Bench
{
    /// <summary>
    /// Isolated cost of one neural tick on the shipped asset. The harness
    /// loads the same carrier the mod loads and steps the real brain with a
    /// scripted sensory frame, so optimization work can be measured without a
    /// game session.
    /// </summary>
    internal static class Program
    {
        private const int WarmupTicks = 40;
        private const int MeasuredTicks = 200;

        private static int Main(string[] args)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            var root = RepositoryRoot();
            var payload = File.ReadAllBytes(Path.Combine(root, "assets", "connectome", "malecns-human-v1.flyb.gz"));
            ModAPI.Texture = Carrier(payload);

            var brain = LifBrain.TryCreate(out var status);
            if (brain == null)
            {
                Console.Error.WriteLine("asset load failed: " + status);
                return 2;
            }

            Console.WriteLine("LOAD " + status);
            Console.WriteLine("neurons=" + brain.NeuronCountForTraining);

            brain.ResetLearning();
            Console.WriteLine("CONFIG shipped");
            if (args.Length > 0 && args[0] == "living")
            {
                var seconds = args.Length > 1 && float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : 900f;
                LivingLoop(brain, true, seconds);
                LivingLoop(brain, false, seconds);
                return 0;
            }
            // Paired runs isolate the learning cost: the same sensory script
            // is stepped once with plasticity active and once disabled.
            var idle = Measure("idle", brain, _ => IdleFrame(), learn: true);
            var idleOff = Measure("idle-off", brain, _ => IdleFrame(), learn: false);
            var walk = Measure("walk", brain, _ => BusyFrame(), learn: true);
            var walkOff = Measure("walk-off", brain, _ => BusyFrame(), learn: false);
            // Repeat an identical learning-on run to expose the noise floor;
            // without it a zero-write scenario can look like a learning cost.
            var walkRepeat = Measure("walk-again", brain, _ => BusyFrame(), learn: true);
            var threat = Measure("threat", brain, ThreatFrame, learn: true);
            var threatOff = Measure("threat-off", brain, ThreatFrame, learn: false);
            Console.WriteLine("PAIRED p50 idle=" + (idle.P50 - idleOff.P50).ToString("0.00", CultureInfo.InvariantCulture) +
                " ms walk=" + (walk.P50 - walkOff.P50).ToString("0.00", CultureInfo.InvariantCulture) +
                " ms threat=" + (threat.P50 - threatOff.P50).ToString("0.00", CultureInfo.InvariantCulture) +
                " ms | noise repeat walk=" + (walkRepeat.P50 - walk.P50).ToString("0.00", CultureInfo.InvariantCulture) + " ms");
            // Adjacent on/off blocks share the same CPU weather, so the median
            // of their paired differences is far more stable than two long runs.
            LearnCost("walk-cost", brain, _ => BusyFrame());
            LearnCost("threat-cost", brain, ThreatFrame);



            LivingLoop(brain, true, 300f);
            LivingLoop(brain, false, 300f);

            foreach (var name in new[] { "light", "vision", "sound", "touch" })
            {
                var frame = IdleFrame();
                if (name == "vision") frame.Vision = .6f;
                else if (name == "sound") frame.Sound = .4f;
                else if (name == "touch") frame.Touch = .3f;
                Count(name, brain, frame);
            }
            return 0;
        }

        private readonly record struct Measurement(double Mean, double P50, double P95, double Max);

        private static Measurement Measure(string name, LifBrain brain, Func<int, SensoryFrame> script, bool learn)
        {
            var samples = new List<double>(MeasuredTicks);
            FlyMotorCommand lastCommand = default;
            for (var i = 0; i < WarmupTicks + MeasuredTicks; i++)
            {
                if (i == 0)
                {
                    brain.ResetLearning();
                    brain.SetLearningEnabled(learn);
                }

                var frame = script(i);
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var command = brain.Step(frame, .05f);
                lastCommand = command;
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (i >= WarmupTicks) samples.Add(elapsed);
            }

            brain.SetLearningEnabled(true);
            samples.Sort();
            var mean = 0d;
            for (var i = 0; i < samples.Count; i++) mean += samples[i];
            mean /= samples.Count;
            Console.WriteLine(
                name.PadRight(6) +
                " mean=" + mean.ToString("0.00", CultureInfo.InvariantCulture) + " ms" +
                "  min=" + samples[0].ToString("0.00", CultureInfo.InvariantCulture) +
                "  p50=" + samples[samples.Count / 2].ToString("0.00", CultureInfo.InvariantCulture) +
                "  p95=" + samples[(int)(samples.Count * .95)].ToString("0.00", CultureInfo.InvariantCulture) +
                "  max=" + samples[samples.Count - 1].ToString("0.00", CultureInfo.InvariantCulture) +
                "  fired=" + brain.FiredCount + " active=" + brain.ActiveCount +
                " pending=" + brain.PendingCount + " processed=" + brain.ProcessedCount +
                "  fwd=" + lastCommand.FlyForward.ToString("0.000", CultureInfo.InvariantCulture) +
                " back=" + lastCommand.FlyBackward.ToString("0.000", CultureInfo.InvariantCulture) +
                " yaw=" + lastCommand.FlyYaw.ToString("0.000", CultureInfo.InvariantCulture) +
                " halt=" + lastCommand.FlyHalt.ToString("0.000", CultureInfo.InvariantCulture) +
                "  writes=" + brain.LearnedEdgeWrites + " edges=" + brain.LearnedEdgeCount +
                "  dopamine=" + brain.Dopamine.ToString("0.000", CultureInfo.InvariantCulture));
            return new Measurement(mean, samples[samples.Count / 2], samples[(int)(samples.Count * .95)], samples[samples.Count - 1]);
        }

        private static void LearnCost(string name, LifBrain brain, Func<int, SensoryFrame> script)
        {
            const int Blocks = 8;
            const int Warmup = 30;
            const int Ticks = 150;
            var on = new List<double>();
            var off = new List<double>();
            var deltas = new List<double>();
            for (var block = 0; block < Blocks; block++)
            {
                var learn = block % 2 == 0;
                brain.ResetLearning();
                brain.SetLearningEnabled(learn);
                for (var i = 0; i < Warmup; i++) brain.Step(script(block * (Warmup + Ticks) + i), .05f);
                var samples = new double[Ticks];
                for (var i = 0; i < Ticks; i++)
                {
                    var started = System.Diagnostics.Stopwatch.GetTimestamp();
                    brain.Step(script(block * (Warmup + Ticks) + Warmup + i), .05f);
                    samples[i] = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }

                Array.Sort(samples);
                var p50 = samples[Ticks / 2];
                if (learn) on.Add(p50); else off.Add(p50);
                if (block % 2 == 1) deltas.Add(on[on.Count - 1] - off[off.Count - 1]);
            }

            brain.SetLearningEnabled(true);
            deltas.Sort();
            var median = deltas[deltas.Count / 2];
            var min = deltas[0];
            var max = deltas[deltas.Count - 1];
            Console.WriteLine("LEARN " + name.PadRight(12) + " on=" + Median(on).ToString("0.00", CultureInfo.InvariantCulture) +
                " ms off=" + Median(off).ToString("0.00", CultureInfo.InvariantCulture) +
                " ms delta-median=" + median.ToString("0.00", CultureInfo.InvariantCulture) +
                " range=" + min.ToString("0.00", CultureInfo.InvariantCulture) + ".." + max.ToString("0.00", CultureInfo.InvariantCulture) +
                "  writes=" + brain.LearnedEdgeWrites + " edges=" + brain.LearnedEdgeCount);
        }

        private static double Median(List<double> values)
        {
            var copy = new List<double>(values);
            copy.Sort();
            return copy[copy.Count / 2];
        }

        private static void LivingLoop(LifBrain brain, bool learn, float seconds)
        {
            brain.Stop();
            brain.ResetLearning();
            brain.SetLearningEnabled(learn);
            var mapper = new Mod.Adapters.PeoplePlaygroundPersonMotorMapper();
            var frame = IdleFrame();
            frame.VelocityValid = true;
            frame.GazeValid = true;
            frame.GazeHeadingDegrees = 0f;
            frame.JointSensingValid = true;
            frame.AngularVelocityValid = true;
            var x = 0f;
            var simTime = 0f;
            var startX = 0f;
            var started = false;
            var walkTicks = 0;
            var measuredTicks = 0;
            var windowWalk = 0;
            var windowTicks = 0;
            var maxSpeed = 0f;
            var maxWalk = 0f;
            var sumWalk = 0d;
            var forwardTicks = 0;
            var backwardTicks = 0;
            var forwardDistance = 0f;
            var backwardDistance = 0f;
            var msTotal = 0d;
            var dopamineSum = 0d;
            var livingSum = 0d;
            var maxDopamine = 0f;
            var maxLiving = 0f;
            var maxMotion = 0f;
            var dopamineAbove = 0;
            var nextReport = 10f;
            while (simTime < seconds)
            {
                // Same adaptive rate as the in-game controller: full rate while
                // the brain reports a bout, fear or a motor request; slow idle
                // rate only when nothing is happening.
                var dt = brain.WantsFastTick ? .1f : .25f;
                var tickStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                var command = brain.Step(frame, dt);
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(tickStarted).TotalMilliseconds;
                var person = mapper.Map(command, frame, dt);
                var speed = person.Walk * 1.4f;
                x += speed * dt;
                simTime += dt;
                frame.Velocity = Math.Abs(speed);
                frame.VelocityX = speed;
                frame.VelocityY = 0f;
                frame.JointMotion = Math.Min(1f, Math.Abs(person.Walk) * .5f);
                frame.AngularVelocity = Math.Abs(person.Head) * 60f;
                if (!started && simTime >= 10f) { startX = x; started = true; }
                if (!started) continue;
                measuredTicks++;
                windowTicks++;
                msTotal += elapsed;
                if (Math.Abs(person.Walk) > .02f) { walkTicks++; windowWalk++; }
                if (person.Walk > .02f) { forwardTicks++; forwardDistance += speed * dt; }
                if (person.Walk < -.02f) { backwardTicks++; backwardDistance += -speed * dt; }
                maxWalk = Math.Max(maxWalk, Math.Abs(command.FlyForward));
                sumWalk += Math.Abs(command.FlyForward);
                maxSpeed = Math.Max(maxSpeed, Math.Abs(speed));
                dopamineSum += Math.Abs(brain.Dopamine);
                livingSum += brain.LastTeacher.Living;
                maxDopamine = Math.Max(maxDopamine, Math.Abs(brain.Dopamine));
                maxLiving = Math.Max(maxLiving, brain.LastTeacher.Living);
                maxMotion = Math.Max(maxMotion, brain.LastTeacher.Motion);
                if (Math.Abs(brain.Dopamine) > .02f) dopamineAbove++;
                if (simTime >= nextReport)
                {
                    nextReport += 10f;
                    var window = 100.0 * windowWalk / Math.Max(1, windowTicks);
                    windowWalk = 0;
                    windowTicks = 0;
                    Console.WriteLine("LIVE" + (learn ? "" : "-off") + " t=" + simTime.ToString("0").PadLeft(3) + "s" +
                        " win=" + window.ToString("0.0", CultureInfo.InvariantCulture) + "%" +
                        " walk=" + (100.0 * walkTicks / Math.Max(1, measuredTicks)).ToString("0.0", CultureInfo.InvariantCulture) + "%" +
                        " x=" + (x - startX).ToString("0.00", CultureInfo.InvariantCulture) +
                        " max=" + maxSpeed.ToString("0.00", CultureInfo.InvariantCulture) +
                        " bouts=" + brain.SpontaneousBoutsForTraining +
                        " writes=" + brain.LearnedEdgeWrites +
                        " edges=" + brain.LearnedEdgeCount +
                        " dopa=" + (dopamineSum / Math.Max(1, measuredTicks)).ToString("0.000", CultureInfo.InvariantCulture) +
                        " living=" + (livingSum / Math.Max(1, measuredTicks)).ToString("0.000", CultureInfo.InvariantCulture));
                }
            }
            Console.WriteLine("LIVE" + (learn ? "" : "-off") + "-SUM walk=" + (100.0 * walkTicks / Math.Max(1, measuredTicks)).ToString("0.0", CultureInfo.InvariantCulture) +
                "% dist=" + (x - startX).ToString("0.00", CultureInfo.InvariantCulture) +
                " mean-ms=" + (msTotal / Math.Max(1, measuredTicks)).ToString("0.00", CultureInfo.InvariantCulture) +
                " bouts=" + brain.SpontaneousBoutsForTraining +
                " writes=" + brain.LearnedEdgeWrites +
                " edges=" + brain.LearnedEdgeCount +
                " dopaMax=" + maxDopamine.ToString("0.000", CultureInfo.InvariantCulture) +
                " dopa>.02=" + dopamineAbove + "/" + measuredTicks +
                " livingMax=" + maxLiving.ToString("0.000", CultureInfo.InvariantCulture) +
                " motionMax=" + maxMotion.ToString("0.000", CultureInfo.InvariantCulture) +
                " fwdTicks=" + forwardTicks + " backTicks=" + backwardTicks +
                " fwdDist=" + forwardDistance.ToString("0.00", CultureInfo.InvariantCulture) +
                " backDist=" + backwardDistance.ToString("0.00", CultureInfo.InvariantCulture) +
                " meanFwd=" + (sumWalk / Math.Max(1, measuredTicks)).ToString("0.000", CultureInfo.InvariantCulture) +
                " maxFwd=" + maxWalk.ToString("0.000", CultureInfo.InvariantCulture));
            Console.WriteLine(brain.LearningSummary.Replace("\n", " | "));
            brain.SetLearningEnabled(true);
        }

        private static void Count(string name, LifBrain brain, SensoryFrame frame)
        {
            long active = 0, pending = 0, fired = 0;
            for (var i = 0; i < 60; i++)
            {
                brain.Step(frame, .05f);
                if (i < 20) continue;
                active += brain.ActiveCount;
                pending += brain.PendingCount;
                fired += brain.FiredCount;
            }

            Console.WriteLine("COUNT " + name.PadRight(7) + " active=" + active / 40 + " pending=" + pending / 40 + " fired=" + fired / 40);
        }

        private static SensoryFrame IdleFrame() => new()
        {
            HealthValid = true,
            Alive = true,
            ConsciousnessValid = true,
            Consciousness = 1f,
            LightValid = true,
            Light = .35f,
            DamageValid = true,
            TiltValid = true,
            JointSensingValid = true,
            VelocityValid = true,
            Balance = 1f
        };

        private static SensoryFrame ThreatFrame(int tick)
        {
            var frame = IdleFrame();
            frame.Vision = .7f;
            frame.Sound = .6f;
            frame.Projectile = tick % 20 < 5 ? .9f : 0f;
            frame.DamageEvent = tick % 20 == 5 ? .6f : 0f;
            frame.VisionDirection = 1f;
            frame.VisionDirectionValid = true;
            frame.Velocity = .8f;
            frame.VelocityX = -.8f;
            frame.VelocityValid = true;
            frame.AngularVelocityValid = true;
            frame.AngularVelocity = tick % 10 < 3 ? 220f : 0f;
            frame.SoundDirection = 1f;
            frame.SoundDirectionValid = true;
            return frame;
        }

        private static SensoryFrame BusyFrame()
        {
            var frame = IdleFrame();
            frame.Vision = .6f;
            frame.Sound = .4f;
            frame.Touch = .3f;
            frame.Velocity = .5f;
            frame.Proprioception = .5f;
            frame.Balance = .3f;
            frame.JointMotion = .4f;
            frame.Fall = .2f;
            return frame;
        }

        private static string RepositoryRoot()
        {
            var current = new DirectoryInfo(AppContext.BaseDirectory);
            while (current is not null && !File.Exists(Path.Combine(current.FullName, "PersonConnectome.slnx"))) current = current.Parent;
            return current?.FullName ?? throw new InvalidOperationException("repository root not found");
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
    }
}
