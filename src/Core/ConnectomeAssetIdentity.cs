namespace Mod.Core
{
    /// <summary>
    /// Single source of truth for the bundled connectome payload.
    ///
    /// The shipped graph is MaleCNS v1.0 with a deterministic, self-contained
    /// bilateral human motor-control module appended. The base subgraph keeps
    /// its original IDs, columns, CSR rows and weights byte for byte; the
    /// augmentation only appends new neurons and new outgoing rows. Counts and
    /// the payload hash therefore identify the augmented file, while
    /// <see cref="BaseNeuronCount"/> and <see cref="BaseEdgeCount"/> remain the
    /// legacy subgraph boundary used by the equivalence gate.
    /// </summary>
    internal static class ConnectomeAssetIdentity
    {
        public const string Dataset = "male-cns:v1.0+human-motor:v1+sensorimotor:v1+cortex:v1+water:v1+insula:v1+callosum:v1+workingmem:v1+cerebellum:v1+basalganglia:v1+dopamine:v1+trained:v1";
        public const string BaseDataset = "male-cns:v1.0";
        public const string DisplayName = "MaleCNS v1.0 + human sensorimotor cortex v1 + water/cortices v1 (trained)";
        public const string ShortName = "MaleCNS+human-cortex-water-trained";

        public const int NeuronCount = 182562;
        public const int EdgeCount = 6413690;
        public const int RetinaCount = 9619;

        // Legacy boundary: IDs below BaseNeuronCount are the untouched
        // MaleCNS v1.0 subgraph.
        public const int BaseNeuronCount = 176422;
        public const int BaseEdgeCount = 6287749;

        public const int AddedNeuronCount = NeuronCount - BaseNeuronCount;
        public const int AddedEdgeCount = EdgeCount - BaseEdgeCount;

        public const int CompressedPayloadBytes = 23269281;
        public const string PayloadSha256 = "F093635E3812BC8BCA55EF07AE9A7FFA0578D0469D0EF94B22EC282620EB2B8A";

        public const string CarrierTexture = "connectome/malecns-human-v1.png";
        public const string AssetBaseName = "malecns-human-v1";
    }
}
