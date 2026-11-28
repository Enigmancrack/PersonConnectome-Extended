namespace Mod.Core
{
    using System.Linq;

    internal sealed partial class LifBrain
    {
        internal static LifBrain CreateForTest(int neuronCount, int[] rows, int[] posts, float[] weights)
        {
            var runtime = new ModAsset
            {
                NeuronCount = neuronCount,
                EdgeCount = posts.Length,
                RowPointers = rows,
                PostIndexes = posts,
                Weights = weights,
                NtSigns = CreateSigns(neuronCount),
                Superclasses = CreateStrings(neuronCount),
                Sides = CreateStrings(neuronCount)
            };
            var brain = new LifBrain(runtime);
            brain.spontaneousEnabled = false;
            return brain;
        }

        internal void EnableSpontaneousForTest()
        {
            spontaneousEnabled = true;
            spontaneousAccumulator = 1f;
        }

        internal void SetSpontaneousEnabledForTest(bool enabled) => spontaneousEnabled = enabled;

        internal void SetTestPopulation(string name, params int[] ids)
        {
            asset.SetPopulation(name, ids);
        }

        internal int[] TestPopulationIds(string name) => asset.Population(name).ToArray();
        internal sbyte TestSignAt(int id) => asset.SignAt(id);
        internal string TestIncoming(int id)
        {
            var list = new System.Text.StringBuilder();
            for (var i = ConnectomeAssetIdentity.BaseNeuronCount; i < asset.NeuronCount; i++)
            {
                for (var e = asset.OutgoingStart(i); e < asset.OutgoingEnd(i); e++)
                {
                    if (asset.TargetAt(e) == id) list.Append(i).Append('(').Append(asset.SignAt(i)).Append(")w=").Append(asset.WeightAt(e).ToString("0.00")).Append(" ");
                }
            }
            return list.ToString();
        }

        internal void DriveTestPopulation(string population, float value)
        {
            Drive(population, value, 0f);
        }

        internal void SetTestDopamine(float value)
        {
            dopamine = value;
        }

        internal bool TestIsPlasticSource(int id) => asset.IsPlasticSource(id);

        internal void SetTestNeuronMetadata(int id, string superclass, string side)
        {
            var runtime = (ModAsset)asset;
            runtime.Superclasses[id] = superclass;
            runtime.Sides[id] = side;
        }

        internal void SetTestFearWeights(float audio, float visual)
        {
            audioFearWeight = Clamp(audio, 0f, 1f);
            visualFearWeight = Clamp(visual, 0f, 1f);
        }

        internal void SetTestPending(int id, float value)
        {
            pendingIds.TryAdd(id);
            pending[id] = value;
            active.TryAdd(id);
        }

        internal void SetTestActiveRange(int count, float value)
        {
            for (var id = 0; id < count; id++)
            {
                pendingIds.TryAdd(id);
                pending[id] = value;
                active.TryAdd(id);
            }
        }

        internal float TestPendingValue(int id) => pendingIds.Contains(id) ? pending[id] : 0f;
        internal float TestPotentialValue(int id) => potential[id];
        internal int TestTraversedEdges
        {
            get
            {
                var count = 0;
                for (var i = 0; i < fired.Count; i++) count += asset.OutgoingEnd(fired[i]) - asset.OutgoingStart(fired[i]);
                return count;
            }
        }
        internal int TestPendingCount => pendingIds.Count;
        internal int TestActiveCount => active.Count;
        internal int TestProcessedCount => processedThisStep;
        internal int TestFiredCount => fired.Count;
        internal float TestSensoryDrive => LastSensoryDrive;
        internal (int Edges, int NonzeroSignMembers) TestPopulationConnectivity(string name)
        {
            var edges = 0;
            var signed = 0;
            foreach (var id in asset.Population(name))
            {
                edges += asset.OutgoingEnd(id) - asset.OutgoingStart(id);
                if (asset.SignAt(id) != 0) signed++;
            }
            return (edges, signed);
        }
        internal long TestSimulationTick => simulationTick;
        internal long TestBacklogCursor => backlogCursor;
        internal int TestDroppedCount => droppedThisStep;
        internal int TestPopulationFiredBySide(string name, string side)
        {
            var ids = asset.Population(name);
            var count = 0;
            for (var i = 0; i < ids.Count; i++)
            {
                var id = ids[i];
                if (asset.SideAt(id) == side && fired.Contains(id)) count++;
            }

            return count;
        }

        internal float TestPopulationActivity(string name, string? side = null) => MotorActivity(name, side);

        internal int TestFiredInRange(int start, int end)
        {
            var count = 0;
            for (var id = Math.Max(0, start); id < end; id++)
            {
                if (fired.Contains(id)) count++;
            }

            return count;
        }
        internal int TestRefractoryActiveCount
        {
            get
            {
                var count = 0;
                for (var i = 0; i < active.Count; i++) if (simulationTick + 1 < refractoryUntil[active[i]]) count++;
                return count;
            }
        }
        internal static string PayloadDigestForTest(byte[] data) => ModAsset.ComputePayloadSha256(data);
        internal static byte[] DecodePayloadForTest(UnityEngine.Texture2D texture) => ModAsset.ReadTexturePayload(texture);
        internal static void ReadAssetForTest(Stream stream)
        {
            using var reader = new ModAsset.ByteReader(stream);
            _ = ModAsset.Read(reader);
        }

        private static sbyte[] CreateSigns(int count)
        {
            var signs = new sbyte[count];
            for (var i = 0; i < signs.Length; i++) signs[i] = 1;
            return signs;
        }

        private static string[] CreateStrings(int count)
        {
            var values = new string[count];
            for (var i = 0; i < values.Length; i++) values[i] = string.Empty;
            return values;
        }
    }
}
