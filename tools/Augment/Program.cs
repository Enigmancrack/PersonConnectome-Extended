using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mod.Augment
{
    /// <summary>
    /// Deterministically appends a synthetic bilateral human motor-control
    /// module to the bundled MaleCNS FLYB graph.
    ///
    /// The base graph is never rewritten: every existing neuron column, CSR
    /// row, edge and weight is copied byte for byte. New neurons are appended
    /// after the last base neuron and only project to other new neurons. The
    /// runtime drives the new afferent populations from the body adapter and
    /// decodes the new motor populations, exactly like the existing fly
    /// sensory and motor annotations.
    ///
    /// The wiring is a fixed, seeded topographic rule set. It is not a
    /// recording of a human connectome; docs/PROVENANCE.md states that
    /// explicitly. The point is to give the substituted human body the
    /// populations it lacks (vestibular, reticulospinal, somatotopic
    /// withdrawal, cerebellar correction) as spiking, plastic tissue rather
    /// than as adapter-side animation.
    /// </summary>
    internal static class Program
    {
        private const string SourceRelative = "assets/connectome/malecns-v1.0.flyb.gz";
        private const string OutputRelative = "assets/connectome/malecns-human-v1.flyb.gz";
        private const string ManifestRelative = "assets/connectome/human-motor-augmentation.json";
        private const string DatasetIdentity = "male-cns:v1.0+human-motor:v1+sensorimotor:v1+cortex:v1+water:v1+insula:v1+callosum:v1+workingmem:v1+cerebellum:v1+basalganglia:v1+dopamine:v1";
        private const int BaseNeuronCount = 176422;
        private const int BaseEdgeCount = 6287749;
        private const int BaseRetinaCount = 9619;
        private const int HumanMotorNeuronCount = 2512;
        private const int SensorimotorNeuronCount = 1552;
        private const int CortexNeuronCount = 1336;
        // v1.8: water geometry and auditory afferents (128) plus V1, A1, SMA,
        // hypothalamus and the spinal swim half-centre (288).
        private const int WaterNeuronCount = 740;
        private const int NewNeuronCount = HumanMotorNeuronCount + SensorimotorNeuronCount + CortexNeuronCount + WaterNeuronCount;
        private const int SomaGridWidth = 50;
        private const int SomaGridDepth = 50;

        private static readonly string[] Regions = ["Head", "Arms", "Legs", "Core"];
        private static readonly string[] Sides = ["L", "R"];
        private static readonly string[] Goals = ["APPROACH", "AVOID", "PANIC", "REST"];
        private static readonly string[] PpcDirections = ["LEFT", "RIGHT", "FRONT", "BACK"];
        private static readonly string[] Programs = ["WALK", "DODGE_L", "DODGE_R", "CROUCH", "KICK", "THRASH", "BACKOFF", "STAGGER", "SWIM"];

        private static int Main(string[] args)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            var root = RepositoryRoot();
            var sourcePath = Path.Combine(root, SourceRelative);
            var outputPath = Path.Combine(root, OutputRelative);
            var manifestPath = Path.Combine(root, ManifestRelative);

            Console.WriteLine("AUGMENT MaleCNS with human motor populations");
            Console.WriteLine("source: " + sourcePath);

            var sourceBytes = File.ReadAllBytes(sourcePath);
            var sourceHash = Sha256(sourceBytes);
            FlybData source;
            using (var stream = new GZipStream(new MemoryStream(sourceBytes), CompressionMode.Decompress))
            using (var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false))
            {
                source = ReadFlyb(reader);
            }

            if (source.NeuronCount != BaseNeuronCount || source.EdgeCount != BaseEdgeCount ||
                source.RetinaCount != BaseRetinaCount)
            {
                throw new InvalidDataException("The source graph is not the expected MaleCNS v1.0 baseline.");
            }

            if (source.Dataset != "male-cns:v1.0")
            {
                throw new InvalidDataException("The source dataset identity is not male-cns:v1.0.");
            }

            var build = BuildAugmentation(source, sourceHash);
            var dataset = DatasetIdentity;
            var trained = TryLoadTrainedWeights(root, out var trainedStatus);
            if (trained != null && trained.Kept && trained.Edges.Count > 0)
            {
                var applied = 0;
                foreach (var trainedEdge in trained.Edges)
                {
                    if (trainedEdge.Index < 0 || trainedEdge.Index >= build.Edges.Count) continue;
                    var weight = Math.Clamp(trainedEdge.RawWeight, 1, 400);
                    var existing = build.Edges[trainedEdge.Index];
                    build.Edges[trainedEdge.Index] = new Edge(existing.Pre, existing.Post, weight);
                    applied++;
                }

                dataset = DatasetIdentity + "+trained:v1";
                Console.WriteLine("applied trained weights: " + applied + " edges");
            }
            else
            {
                Console.WriteLine("trained-weights.json: " + trainedStatus);
            }

            var rawBytes = WriteFlyb(source, build, dataset);
            var compressed = Compress(rawBytes);

            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.WriteAllBytes(outputPath, compressed);

            var outputHash = Sha256(compressed);
            var manifest = new AugmentationManifest
            {
                Source = SourceRelative,
                Output = OutputRelative,
                Dataset = dataset,
                SourceSha256 = sourceHash,
                SourceBytes = sourceBytes.Length,
                OutputSha256 = outputHash,
                OutputBytes = compressed.Length,
                RawBytes = rawBytes.Length,
                NeuronCount = source.NeuronCount + build.Neurons.Count,
                EdgeCount = source.EdgeCount + build.Edges.Count,
                RetinaCount = source.RetinaCount,
                AddedNeurons = build.Neurons.Count,
                AddedEdges = build.Edges.Count,
                TrainedEdges = trained != null && trained.Kept ? trained.Edges.Count : 0,
                Seed = "xorshift64* per wiring rule, FNV-1a rule seed",
                Groups = build.Groups.Select(GroupManifest.From).ToList(),
                Rules = build.RuleCounts.Select(pair => new RuleManifest { Rule = pair.Key, Edges = pair.Value }).ToList()
            };
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions) + "\n", new UTF8Encoding(false));

            Console.WriteLine("wrote " + outputPath);
            Console.WriteLine("neurons=" + manifest.NeuronCount + " edges=" + manifest.EdgeCount +
                " added=" + manifest.AddedNeurons + "/" + manifest.AddedEdges);
            Console.WriteLine("raw=" + rawBytes.Length + " gzip=" + compressed.Length + " sha256=" + outputHash);
            Console.WriteLine("manifest: " + manifestPath);
            return 0;
        }

        private static string RepositoryRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "PersonConnectome.slnx")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }

            throw new InvalidOperationException("Could not locate the repository root.");
        }

        private static BuildResult BuildAugmentation(FlybData source, string sourceHash)
        {
            var build = new BuildResult();
            var groups = new Dictionary<string, Group>(StringComparer.Ordinal);

            Group Add(string type, int count, string side, string superclass, string neuronClass, string subclass,
                sbyte sign, string? region = null)
            {
                if (groups.ContainsKey(type)) throw new InvalidOperationException("Duplicate group " + type);
                var localStart = build.Neurons.Count;
                var start = BaseNeuronCount + localStart;
                for (var i = 0; i < count; i++)
                {
                    build.Neurons.Add(new NeuronSpec
                    {
                        Type = type,
                        Superclass = superclass,
                        Class = neuronClass,
                        Subclass = subclass,
                        Side = side,
                        Sign = sign,
                        X = 45000f + (localStart + i) % SomaGridWidth * 140f,
                        Y = 30000f + (localStart + i) / (SomaGridWidth * SomaGridDepth) * 140f,
                        Z = 65000f + (localStart + i) / SomaGridWidth % SomaGridDepth * 140f
                    });
                }

                var group = new Group(type, start, count, side, region, superclass, neuronClass, subclass, sign);
                groups.Add(type, group);
                build.Groups.Add(group);
                return group;
            }

            void AddBilateral(string baseName, int count, string superclass, string neuronClass, string subclass,
                sbyte sign, string? region = null, string subclassSuffix = "")
            {
                foreach (var side in Sides)
                {
                    Add("HM_" + baseName + "_" + side, count, side, superclass, neuronClass,
                        subclass + subclassSuffix, sign, region);
                }
            }

            // ---- Afferents -------------------------------------------------
            var ot = new List<Group>();
            for (var tier = 1; tier <= 4; tier++)
            {
                AddBilateral("OT_T" + tier, 16, "human_sensory", "vestibular", "vestibular_otolith_t" + tier, 1);
            }

            for (var tier = 1; tier <= 2; tier++)
            {
                AddBilateral("CA_T" + tier, 16, "human_sensory", "vestibular", "vestibular_canal_t" + tier, 1);
            }

            foreach (var modality in new[] { "POSITION", "MOTION", "LOAD" })
            {
                for (var tier = 1; tier <= 2; tier++)
                {
                    AddBilateral("PROP_" + modality + "_T" + tier, 8, "human_sensory", "proprioceptive",
                        "proprio_" + modality.ToLowerInvariant() + "_t" + tier, 1);
                }
            }

            var nociceptors = new Dictionary<string, List<Group>>(StringComparer.Ordinal);
            foreach (var region in Regions)
            {
                nociceptors[region] = [];
                for (var tier = 1; tier <= 3; tier++)
                {
                    foreach (var side in Sides)
                    {
                        nociceptors[region].Add(Add("HM_NOC_" + region + "_T" + tier + "_" + side, 8, side,
                            "human_sensory", "nociceptive", "nociceptive_" + region.ToLowerInvariant() + "_t" + tier,
                            1, region));
                    }
                }
            }

            for (var tier = 1; tier <= 2; tier++)
            {
                AddBilateral("ERR_T" + tier, 8, "human_sensory", "cerebellar", "cerebellar_error_t" + tier, 1);
            }

            // Water geometry: head depth below the local surface and the
            // floating (head-clear) state are separate receptor tiers. The
            // adapter measures them; the graph learns what they predict.
            for (var tier = 1; tier <= 2; tier++)
            {
                AddBilateral("WDEPTH_T" + tier, 8, "human_sensory", "water_depth", "water_depth_t" + tier, 1);
                AddBilateral("WSURF_T" + tier, 8, "human_sensory", "water_surface", "water_surface_t" + tier, 1);
            }

            // Auditory spectrum: low and high bands are separate receptor
            // channels because A1 learns different predictions for each.
            for (var tier = 1; tier <= 2; tier++)
            {
                AddBilateral("AUD_LOW_T" + tier, 8, "human_sensory", "auditory", "auditory_low_t" + tier, 1);
                AddBilateral("AUD_HIGH_T" + tier, 8, "human_sensory", "auditory", "auditory_high_t" + tier, 1);
            }

            // ---- Brainstem -------------------------------------------------
            AddBilateral("VN", 96, "human_interneuron", "vestibular", "vestibular_nucleus", 1);
            AddBilateral("VNI", 48, "human_interneuron", "vestibular", "vestibular_inhibitory", -1);
            AddBilateral("VS", 64, "human_motor", "vestibular", "vestibulospinal", 1);
            AddBilateral("RF", 96, "human_motor", "reticular", "reticulospinal", 1);
            AddBilateral("RFI", 48, "human_interneuron", "reticular", "reticular_inhibitory", -1);
            AddBilateral("IO", 16, "human_interneuron", "cerebellar", "inferior_olive", 1);

            // ---- Spinal ----------------------------------------------------
            var wdr = new Dictionary<string, List<Group>>(StringComparer.Ordinal);
            var with = new Dictionary<string, List<Group>>(StringComparer.Ordinal);
            var inh = new Dictionary<string, List<Group>>(StringComparer.Ordinal);
            var flex = new Dictionary<string, List<Group>>(StringComparer.Ordinal);
            var ext = new Dictionary<string, List<Group>>(StringComparer.Ordinal);
            foreach (var region in Regions)
            {
                wdr[region] = [];
                with[region] = [];
                inh[region] = [];
                flex[region] = [];
                ext[region] = [];
                foreach (var side in Sides)
                {
                    wdr[region].Add(Add("HM_WDR_" + region + "_" + side, 16, side, "human_interneuron",
                        "spinal", "wdr_" + region.ToLowerInvariant(), 1, region));
                    with[region].Add(Add("HM_WITH_" + region + "_" + side, 12, side, "human_interneuron",
                        "spinal", "withdrawal_" + region.ToLowerInvariant(), 1, region));
                    inh[region].Add(Add("HM_INH_" + region + "_" + side, 8, side, "human_interneuron",
                        "spinal", "crossed_inhibitory_" + region.ToLowerInvariant(), -1, region));
                    flex[region].Add(Add("HM_FLEX_" + region + "_" + side, 16, side, "human_motor",
                        "spinal", "flexor_" + region.ToLowerInvariant(), 1, region));
                    ext[region].Add(Add("HM_EXT_" + region + "_" + side, 16, side, "human_motor",
                        "spinal", "extensor_" + region.ToLowerInvariant(), 1, region));
                }
            }

            AddBilateral("SUP", 48, "human_motor", "spinal", "support", 1);

            // ---- Cerebellum ------------------------------------------------
            AddBilateral("GRC", 192, "human_interneuron", "cerebellar", "granule", 1);
            AddBilateral("PKJ", 48, "human_interneuron", "cerebellar", "purkinje", -1);
            AddBilateral("DCN", 48, "human_motor", "cerebellar", "deep_nucleus", 1);
            AddBilateral("GOLGI", 24, "human_interneuron", "cerebellar", "golgi", -1);

            // ---- Sensorimotor core ----------------------------------------
            // Four explicitly developed regions, each with its own local
            // interneurons and its own topographic channel. The thalamus
            // relays and gates the sensory volley; S1 builds a somatotopic
            // representation with feed-forward and lateral inhibition; M1
            // emits the descending command; the basal ganglia select among
            // the competing cortical channels. Every population is ordinary
            // spiking tissue appended after the human motor module, so the
            // existing IDs, rows and equivalence boundary stay untouched.
            var thalRelay = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var thalTrn = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var thalIn = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var s1L4 = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var s1L23 = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var s1In = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var m1L23 = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var m1L5 = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var m1In = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var bgD1 = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var bgD2 = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var bgGpe = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var bgGpi = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var bgStn = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            foreach (var region in Regions)
            {
                thalRelay[region] = new Group[2];
                thalTrn[region] = new Group[2];
                thalIn[region] = new Group[2];
                s1L4[region] = new Group[2];
                s1L23[region] = new Group[2];
                s1In[region] = new Group[2];
                m1L23[region] = new Group[2];
                m1L5[region] = new Group[2];
                m1In[region] = new Group[2];
                bgD1[region] = new Group[2];
                bgD2[region] = new Group[2];
                bgGpe[region] = new Group[2];
                bgGpi[region] = new Group[2];
                bgStn[region] = new Group[2];
                for (var s = 0; s < Sides.Length; s++)
                {
                    var side = Sides[s];
                    thalRelay[region][s] = Add("HM_THAL_RELAY_" + region + "_" + side, 16, side,
                        "human_interneuron", "thalamus", "thalamic_relay", 1, region);
                    thalTrn[region][s] = Add("HM_THAL_TRN_" + region + "_" + side, 8, side,
                        "human_interneuron", "thalamus", "thalamic_reticular", -1, region);
                    thalIn[region][s] = Add("HM_THAL_IN_" + region + "_" + side, 6, side,
                        "human_interneuron", "thalamus", "thalamic_inhibitory", -1, region);
                    s1L4[region][s] = Add("HM_S1_L4_" + region + "_" + side, 12, side,
                        "human_interneuron", "somatosensory_cortex", "s1_layer4", 1, region);
                    s1L23[region][s] = Add("HM_S1_L23_" + region + "_" + side, 27, side,
                        "human_interneuron", "somatosensory_cortex", "s1_layer23", 1, region);
                    s1In[region][s] = Add("HM_S1_IN_" + region + "_" + side, 6, side,
                        "human_interneuron", "somatosensory_cortex", "s1_inhibitory", -1, region);
                    m1L23[region][s] = Add("HM_M1_L23_" + region + "_" + side, 16, side,
                        "human_motor", "motor_cortex", "m1_layer23", 1, region);
                    m1L5[region][s] = Add("HM_M1_L5_" + region + "_" + side, 23, side,
                        "human_motor", "motor_cortex", "cortical_output", 1, region);
                    m1In[region][s] = Add("HM_M1_IN_" + region + "_" + side, 6, side,
                        "human_interneuron", "motor_cortex", "m1_inhibitory", -1, region);
                    bgD1[region][s] = Add("HM_BG_D1_" + region + "_" + side, 20, side,
                        "human_interneuron", "basal_ganglia", "striatum_d1", -1, region);
                    bgD2[region][s] = Add("HM_BG_D2_" + region + "_" + side, 20, side,
                        "human_interneuron", "basal_ganglia", "striatum_d2", -1, region);
                    bgGpe[region][s] = Add("HM_BG_GPE_" + region + "_" + side, 12, side,
                        "human_interneuron", "basal_ganglia", "gpe", -1, region);
                    bgGpi[region][s] = Add("HM_BG_GPI_" + region + "_" + side, 8, side,
                        "human_interneuron", "basal_ganglia", "gpi", -1, region);
                    bgStn[region][s] = Add("HM_BG_STN_" + region + "_" + side, 8, side,
                        "human_interneuron", "basal_ganglia", "stn", 1, region);
                }
            }

            var daBurst = new Group[2];
            var daDip = new Group[2];
            for (var s = 0; s < Sides.Length; s++)
            {
                daBurst[s] = Add("HM_DA_BURST_" + Sides[s], 12, Sides[s],
                    "human_modulatory", "dopamine", "dopamine_burst", 1);
                daDip[s] = Add("HM_DA_DIP_" + Sides[s], 12, Sides[s],
                    "human_modulatory", "dopamine", "dopamine_dip", 1);
            }

            // ---- Human cortex (goal-directed behaviour) --------------------
            // Visual classification afferents. A class is a sensor encoder:
            // person, object, cliff and projectile each carry their own
            // bearing and strength, and the cortex learns what each means.
            foreach (var tier in new[] { 1, 2 })
            {
                AddBilateral("VIS_PERSON_T" + tier, 8, "human_sensory", "visual", "person_t" + tier, 1);
                AddBilateral("VIS_CLIFF_T" + tier, 8, "human_sensory", "visual", "cliff_t" + tier, 1);
                AddBilateral("VIS_PROJ_T" + tier, 8, "human_sensory", "visual", "projectile_t" + tier, 1);
                AddBilateral("VIS_OBJ_T" + tier, 8, "human_sensory", "visual", "object_t" + tier, 1);
            }

            // Per-region joint angle afferents: the somatotopic cortex needs
            // to know where each limb is, not only the body-wide maximum.
            foreach (var region in Regions)
            {
                foreach (var side in Sides)
                {
                    for (var tier = 1; tier <= 2; tier++)
                    {
                        Add("HM_JA_" + region + "_T" + tier + "_" + side, 8, side,
                            "human_sensory", "proprioceptive",
                            "joint_angle_" + region.ToLowerInvariant() + "_t" + tier, 1, region);
                    }
                }
            }

            AddBilateral("GRIP_T1", 8, "human_sensory", "tactile", "grip_t1", 1);

            // Water pressure and hypoxia as distinct cortex afferents. Water
            // pressure drives the panic thrash; hypoxia is an inhibitory
            // interoceptive channel (ATP depletion silences neurons) that
            // exhausts the thrash again.
            AddBilateral("SUB_T1", 8, "human_sensory", "mechanosensory", "submerge_t1", 1);
            for (var tier = 1; tier <= 2; tier++)
            {
                AddBilateral("HYP_T" + tier, 8, "human_sensory", "interoceptive", "hypoxia_t" + tier, -1);
            }

            // Ascending arousal system: the brainstem wakefulness channel the
            // cortex depends on. Inhibited by the pain cortex under massive
            // nociception, which is the network-level analogue of the
            // hypoperfusion/ARAS disconnection that ends consciousness.
            var aras = new Group[2];
            var arasIn = new Group[2];
            for (var s = 0; s < Sides.Length; s++)
            {
                aras[s] = Add("HM_ARAS_" + Sides[s], 16, Sides[s], "human_modulatory", "arousal", "aras", 1);
                arasIn[s] = Add("HM_ARAS_IN_" + Sides[s], 8, Sides[s], "human_interneuron", "arousal", "aras_inhibitory", -1);
            }

            // Pain (insular) cortex: nociception converges here; its output
            // triggers stagger/panic and, past a threshold, the collapse.
            var insPy = new Group[2];
            var insIn = new Group[2];
            var insOut = new Group[2];
            for (var s = 0; s < Sides.Length; s++)
            {
                insPy[s] = Add("HM_INS_PY_" + Sides[s], 16, Sides[s], "human_interneuron", "pain", "insular_pyramidal", 1);
                insIn[s] = Add("HM_INS_IN_" + Sides[s], 8, Sides[s], "human_interneuron", "pain", "insular_inhibitory", -1);
                insOut[s] = Add("HM_INS_OUT_" + Sides[s], 12, Sides[s], "human_motor", "pain", "insular_output", 1);
            }

            // Prefrontal cortex: four competing goal channels, each with its
            // own working-memory ring that holds the goal after the stimulus
            // disappears. Goals: approach, avoid, panic, rest.
            var pfcPy = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var pfcIn = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var pfcWm = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            foreach (var goal in Goals)
            {
                pfcPy[goal] = new Group[2];
                pfcIn[goal] = new Group[2];
                pfcWm[goal] = new Group[2];
                for (var s = 0; s < Sides.Length; s++)
                {
                    pfcPy[goal][s] = Add("HM_PFC_PY_" + goal + "_" + Sides[s], 12, Sides[s],
                        "human_interneuron", "prefrontal", "pfc_pyramid_" + goal.ToLowerInvariant(), 1);
                    pfcIn[goal][s] = Add("HM_PFC_IN_" + goal + "_" + Sides[s], 4, Sides[s],
                        "human_interneuron", "prefrontal", "pfc_inhibitory", -1);
                    pfcWm[goal][s] = Add("HM_PFC_WM_" + goal + "_" + Sides[s], 8, Sides[s],
                        "human_interneuron", "prefrontal", "pfc_wm_" + goal.ToLowerInvariant(), 1);
                }
            }

            // Posterior parietal cortex: the sensorimotor transformation.
            // Cue bearing on one side drives direction channels (left/right/
            // front/back) that select the matching premotor program.
            var ppcPy = new Group[2];
            var ppcIn = new Group[2];
            var ppcOut = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            for (var s = 0; s < Sides.Length; s++)
            {
                ppcPy[s] = Add("HM_PPC_PY_" + Sides[s], 12, Sides[s], "human_interneuron", "parietal", "ppc_pyramidal", 1);
                ppcIn[s] = Add("HM_PPC_IN_" + Sides[s], 4, Sides[s], "human_interneuron", "parietal", "ppc_inhibitory", -1);
            }
            foreach (var direction in PpcDirections)
            {
                ppcOut[direction] = new Group[2];
                for (var s = 0; s < Sides.Length; s++)
                {
                    ppcOut[direction][s] = Add("HM_PPC_OUT_" + direction + "_" + Sides[s], 6, Sides[s],
                        "human_interneuron", "parietal", "ppc_direction_" + direction.ToLowerInvariant(), 1);
                }
            }

            // Premotor action programs. Each program is its own winner-take-
            // all channel: walk, dodge left/right, crouch, kick, thrash,
            // back off and stagger. The selected program drives the cortical
            // flexor/extensor split below.
            var pmPy = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var pmIn = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var pmOut = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            foreach (var program in Programs)
            {
                pmPy[program] = new Group[2];
                pmIn[program] = new Group[2];
                pmOut[program] = new Group[2];
                for (var s = 0; s < Sides.Length; s++)
                {
                    pmPy[program][s] = Add("HM_PM_PY_" + program + "_" + Sides[s], 10, Sides[s],
                        "human_interneuron", "premotor", "pm_pyramid_" + program.ToLowerInvariant(), 1);
                    pmIn[program][s] = Add("HM_PM_IN_" + program + "_" + Sides[s], 4, Sides[s],
                        "human_interneuron", "premotor", "pm_inhibitory", -1);
                    pmOut[program][s] = Add("HM_PM_OUT_" + program + "_" + Sides[s], 8, Sides[s],
                        "human_motor", "premotor", "pm_output_" + program.ToLowerInvariant(), 1);
                }
            }

            // Enhanced M1: the antagonist split. Cortical flexor and extensor
            // commands per body region; the decoded direction of a limb is the
            // difference between them (population-vector coding), not a single
            // firing rate.
            var m1Flex = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            var m1Ext = new Dictionary<string, Group[]>(StringComparer.Ordinal);
            foreach (var region in Regions)
            {
                m1Flex[region] = new Group[2];
                m1Ext[region] = new Group[2];
                for (var s = 0; s < Sides.Length; s++)
                {
                    m1Flex[region][s] = Add("HM_M1_FLEX_" + region + "_" + Sides[s], 8, Sides[s],
                        "human_motor", "motor_cortex", "cortical_flexor", 1, region);
                    m1Ext[region][s] = Add("HM_M1_EXT_" + region + "_" + Sides[s], 8, Sides[s],
                        "human_motor", "motor_cortex", "cortical_extensor", 1, region);
                }
            }

            // Hippocampus: DG (sparse, competitive) -> CA3 (recurrent
            // attractor) -> CA1 (readout). Familiar cues draw approach
            // through CA1; novelty decays with habituation in-game.
            var hcDg = new Group[2];
            var hcCa3 = new Group[2];
            var hcCa1 = new Group[2];
            var hcIn = new Group[2];
            for (var s = 0; s < Sides.Length; s++)
            {
                hcDg[s] = Add("HM_HC_DG_" + Sides[s], 16, Sides[s], "human_interneuron", "hippocampus", "dg_granule", 1);
                hcCa3[s] = Add("HM_HC_CA3_" + Sides[s], 16, Sides[s], "human_interneuron", "hippocampus", "ca3_pyramidal", 1);
                hcCa1[s] = Add("HM_HC_CA1_" + Sides[s], 8, Sides[s], "human_interneuron", "hippocampus", "ca1_pyramidal", 1);
                hcIn[s] = Add("HM_HC_IN_" + Sides[s], 8, Sides[s], "human_interneuron", "hippocampus", "hc_inhibitory", -1);
            }

            // Amygdala: lateral nucleus (sensory input) -> central nucleus
            // (fear expression). The central nucleus drives the avoid and
            // panic goals and the freeze/crouch program.
            var amLa = new Group[2];
            var amCe = new Group[2];
            var amIn = new Group[2];
            for (var s = 0; s < Sides.Length; s++)
            {
                amLa[s] = Add("HM_AM_LA_" + Sides[s], 12, Sides[s], "human_interneuron", "amygdala", "lateral_amygdala", 1);
                amCe[s] = Add("HM_AM_CE_" + Sides[s], 8, Sides[s], "human_interneuron", "amygdala", "central_amygdala", 1);
                amIn[s] = Add("HM_AM_IN_" + Sides[s], 4, Sides[s], "human_interneuron", "amygdala", "amygdala_inhibitory", -1);
            }

            // V1: the primary visual cortex. The classified visual afferents
            // (person, cliff, projectile, object) are the input sheet; L4
            // relays to L2/3, which projects to PPC and the amygdala. The
            // column is a canonical cortical microcircuit, not a feature
            // detector with a hand-written meaning.
            var v1L4 = new Group[2];
            var v1L23 = new Group[2];
            var v1In = new Group[2];
            // A1: the primary auditory cortex, fed by the low/high spectral
            // channels. Same L4 -> L2/3 -> association microcircuit.
            var a1L4 = new Group[2];
            var a1L23 = new Group[2];
            var a1In = new Group[2];
            // SMA: an internally generated motor sequence. It receives the
            // premotor program outputs and projects to M1 and the spinal
            // swim half-centre, so a selected program can recruit a
            // multi-joint sequence instead of a single pulse.
            var smaL23 = new Group[2];
            var smaIn = new Group[2];
            var smaOut = new Group[2];
            // Hypothalamus: air hunger (depth, surface, hypoxia) and thermal
            // defence. The air-hunger pool excites the SWIM program and the
            // panic/thrash path; it is the homeostatic trigger, not a
            // scripted drowning state.
            var hypAir = new Group[2];
            var hypIn = new Group[2];
            // Spinal swim half-centre: an E/I relaxation oscillator per side
            // (E excites I, I inhibits E) with crossed E -> contralateral I
            // coupling. The two sides lock in antiphase; the output pool is
            // the readout, not a pattern generator of its own.
            var swimE = new Group[2];
            var swimI = new Group[2];
            var swimFlexOut = new Group[2];
            var swimExtOut = new Group[2];
            var insulaIn = new Group[2];
            var insulaL23 = new Group[2];
            var insulaInh = new Group[2];
            var wmIn = new Group[2];
            var wmHold = new Group[2];
            var wmOut = new Group[2];
            var cbIn = new Group[2];
            var cbCompare = new Group[2];
            var cbOut = new Group[2];
            var bgGo = new Group[2];
            var bgNoGo = new Group[2];
            var bgOut = new Group[2];
            var daVta = new Group[2];
            var daSn = new Group[2];
            var daOut = new Group[2];
            for (var s = 0; s < Sides.Length; s++)
            {
                var side = Sides[s];
                v1L4[s] = Add("HM_V1_L4_" + side, 16, side, "human_interneuron", "visual_cortex", "v1_layer4", 1);
                v1L23[s] = Add("HM_V1_L23_" + side, 16, side, "human_interneuron", "visual_cortex", "v1_layer23", 1);
                v1In[s] = Add("HM_V1_IN_" + side, 6, side, "human_interneuron", "visual_cortex", "v1_inhibitory", -1);
                a1L4[s] = Add("HM_A1_L4_" + side, 16, side, "human_interneuron", "auditory_cortex", "a1_layer4", 1);
                a1L23[s] = Add("HM_A1_L23_" + side, 16, side, "human_interneuron", "auditory_cortex", "a1_layer23", 1);
                a1In[s] = Add("HM_A1_IN_" + side, 6, side, "human_interneuron", "auditory_cortex", "a1_inhibitory", -1);
                smaL23[s] = Add("HM_SMA_L23_" + side, 12, side, "human_interneuron", "supplementary_motor", "sma_layer23", 1);
                smaIn[s] = Add("HM_SMA_IN_" + side, 4, side, "human_interneuron", "supplementary_motor", "sma_inhibitory", -1);
                smaOut[s] = Add("HM_SMA_OUT_" + side, 8, side, "human_motor", "supplementary_motor", "sma_output", 1);
                hypAir[s] = Add("HM_HYP_AIR_" + side, 12, side, "human_interneuron", "hypothalamus", "hypothalamus_air", 1);
                hypIn[s] = Add("HM_HYP_IN_" + side, 4, side, "human_interneuron", "hypothalamus", "hypothalamus_inhibitory", -1);
                swimE[s] = Add("HM_SWIM_E_" + side, 12, side, "human_interneuron", "spinal_cpg", "swim_extensor_" + side.ToLowerInvariant(), 1);
                swimI[s] = Add("HM_SWIM_I_" + side, 8, side, "human_interneuron", "spinal_cpg", "swim_inhibitory_" + side.ToLowerInvariant(), -1);
                swimFlexOut[s] = Add("HM_SWIM_OUT_FLEX_" + side, 8, side, "human_motor", "spinal_cpg", "swim_flex_output", 1);
                swimExtOut[s] = Add("HM_SWIM_OUT_EXT_" + side, 8, side, "human_motor", "spinal_cpg", "swim_extend_output", 1);
                insulaIn[s] = Add("HM_IC_IN_" + side, 12, side, "human_interneuron", "insula", "ic_input", 1);
                insulaL23[s] = Add("HM_IC_L23_" + side, 12, side, "human_interneuron", "insula", "ic_association", 1);
                insulaInh[s] = Add("HM_IC_INH_" + side, 4, side, "human_interneuron", "insula", "ic_inhibitory", -1);
                wmIn[s] = Add("HM_WM_IN_" + side, 8, side, "human_interneuron", "working_memory", "wm_input", 1);
                wmHold[s] = Add("HM_WM_HOLD_" + side, 16, side, "human_interneuron", "working_memory", "wm_hold", 1);
                wmOut[s] = Add("HM_WM_OUT_" + side, 8, side, "human_interneuron", "working_memory", "wm_output", 1);
                cbIn[s] = Add("HM_CB_IN_" + side, 8, side, "human_interneuron", "cerebellum", "cb_input", 1);
                cbCompare[s] = Add("HM_CB_CMP_" + side, 12, side, "human_interneuron", "cerebellum", "cb_compare", 1);
                cbOut[s] = Add("HM_CB_OUT_" + side, 8, side, "human_interneuron", "cerebellum", "cb_output", 1);
                bgGo[s] = Add("HM_BG_GO_" + side, 8, side, "human_interneuron", "basal_ganglia", "bg_go", 1);
                bgNoGo[s] = Add("HM_BG_NOGO_" + side, 8, side, "human_interneuron", "basal_ganglia", "bg_nogo", -1);
                bgOut[s] = Add("HM_BG_OUT_" + side, 6, side, "human_interneuron", "basal_ganglia", "bg_output", 1);
                daVta[s] = Add("HM_DA_VTA_" + side, 8, side, "human_modulatory", "dopamine", "da_vta", 1);
                daSn[s] = Add("HM_DA_SN_" + side, 6, side, "human_modulatory", "dopamine", "da_sn", 1);
                daOut[s] = Add("HM_DA_OUT_" + side, 8, side, "human_modulatory", "dopamine", "da_output", 1);
            }


            if (build.Neurons.Count != NewNeuronCount)
            {
                throw new InvalidOperationException("Population plan changed: " + build.Neurons.Count + " neurons.");
            }

            // ---- Wiring helpers -------------------------------------------
            Group G(string type) => groups[type];
            Group[] T(params string[] types) => types.Select(G).ToArray();
            List<int> SideGroups(IEnumerable<Group> source, string side) =>
                source.Where(group => group.Side == side).SelectMany(group => group.Ids).ToList();
            List<int> RegionSide(IReadOnlyDictionary<string, List<Group>> source, string region, string side) =>
                source[region].Where(group => group.Side == side).SelectMany(group => group.Ids).ToList();

            var otGroups = T("HM_OT_T1_L", "HM_OT_T1_R", "HM_OT_T2_L", "HM_OT_T2_R", "HM_OT_T3_L", "HM_OT_T3_R", "HM_OT_T4_L", "HM_OT_T4_R");
            var caGroups = T("HM_CA_T1_L", "HM_CA_T1_R", "HM_CA_T2_L", "HM_CA_T2_R");
            var propGroups = T("HM_PROP_POSITION_T1_L", "HM_PROP_POSITION_T1_R", "HM_PROP_POSITION_T2_L", "HM_PROP_POSITION_T2_R",
                "HM_PROP_MOTION_T1_L", "HM_PROP_MOTION_T1_R", "HM_PROP_MOTION_T2_L", "HM_PROP_MOTION_T2_R",
                "HM_PROP_LOAD_T1_L", "HM_PROP_LOAD_T1_R", "HM_PROP_LOAD_T2_L", "HM_PROP_LOAD_T2_R");
            var errGroups = T("HM_ERR_T1_L", "HM_ERR_T1_R", "HM_ERR_T2_L", "HM_ERR_T2_R");
            var vnGroups = T("HM_VN_L", "HM_VN_R");
            var vniGroups = T("HM_VNI_L", "HM_VNI_R");
            var vsGroups = T("HM_VS_L", "HM_VS_R");
            var rfGroups = T("HM_RF_L", "HM_RF_R");
            var rfiGroups = T("HM_RFI_L", "HM_RFI_R");
            var ioGroups = T("HM_IO_L", "HM_IO_R");
            var supGroups = T("HM_SUP_L", "HM_SUP_R");
            var grcGroups = T("HM_GRC_L", "HM_GRC_R");
            var pkjGroups = T("HM_PKJ_L", "HM_PKJ_R");
            var dcnGroups = T("HM_DCN_L", "HM_DCN_R");
            var golgiGroups = T("HM_GOLGI_L", "HM_GOLGI_R");
            var subGroups = T("HM_SUB_T1_L", "HM_SUB_T1_R");
            var hypGroups = T("HM_HYP_T1_L", "HM_HYP_T1_R", "HM_HYP_T2_L", "HM_HYP_T2_R");

            var seen = new HashSet<long>();
            void Connect(string rule, IReadOnlyList<int> pre, IReadOnlyList<int> post, int perPost, int minWeight, int maxWeight)
            {
                if (pre.Count == 0 || post.Count == 0) return;
                var rng = new Rng(StableSeed(rule));
                var pool = pre.ToArray();
                var added = 0;
                foreach (var target in post)
                {
                    var take = Math.Min(perPost, pool.Length);
                    for (var k = 0; k < take; k++)
                    {
                        var j = k + (int)(rng.Next() % (ulong)(pool.Length - k));
                        (pool[k], pool[j]) = (pool[j], pool[k]);
                        var source = pool[k];
                        var key = ((long)source << 32) | (uint)target;
                        if (!seen.Add(key)) continue;
                        var weight = minWeight + (int)(rng.Next() % (ulong)(maxWeight - minWeight + 1));
                        build.Edges.Add(new Edge(source, target, weight));
                        added++;
                    }
                }

                if (added == 0) return;
                build.RuleCounts.TryGetValue(rule, out var prior);
                build.RuleCounts[rule] = prior + added;
            }

            // ---- Vestibular and reticular ---------------------------------
            foreach (var side in Sides)
            {
                var other = side == "L" ? "R" : "L";
                Connect("otolith->vestibular-nucleus:" + side, SideGroups(otGroups, side), SideGroups(vnGroups, side), 10, 10, 18);
                Connect("canal->vestibular-nucleus:" + side, SideGroups(caGroups, side), SideGroups(vnGroups, side), 6, 10, 18);
                Connect("vestibular-nucleus->inhibitory:" + side, SideGroups(vnGroups, side), SideGroups(vniGroups, side), 8, 8, 14);
                Connect("vestibular-inhibitory->nucleus:" + side, SideGroups(vniGroups, side), SideGroups(vnGroups, side), 6, 6, 12);
                Connect("vestibular-nucleus->vestibulospinal:" + side, SideGroups(vnGroups, side), SideGroups(vsGroups, side), 12, 10, 18);
                Connect("vestibular-nucleus->reticulospinal:" + side, SideGroups(vnGroups, side), SideGroups(rfGroups, side), 12, 10, 18);
                Connect("vestibular-nucleus->deep-nucleus:" + side, SideGroups(vnGroups, side), SideGroups(dcnGroups, side), 8, 8, 14);
                Connect("vestibular-nucleus->granule:" + side, SideGroups(vnGroups, side), SideGroups(grcGroups, side), 8, 6, 12);
                Connect("vestibular-nucleus->olive:" + side, SideGroups(vnGroups, side), SideGroups(ioGroups, side), 6, 8, 14);
                Connect("reticulospinal->reticular-inhibitory:" + side, SideGroups(rfGroups, side), SideGroups(rfiGroups, side), 6, 8, 14);
                Connect("reticular-inhibitory->reticulospinal:" + side, SideGroups(rfiGroups, side), SideGroups(rfGroups, side), 6, 6, 12);
                Connect("vestibulospinal->extensor:" + side, SideGroups(vsGroups, side), SideGroups(ext["Arms"], side).Concat(SideGroups(ext["Legs"], side)).Concat(SideGroups(ext["Core"], side)).ToList(), 8, 10, 16);
                Connect("vestibulospinal->support:" + side, SideGroups(vsGroups, side), SideGroups(supGroups, side), 8, 10, 16);
                Connect("reticulospinal->extensor:" + side, SideGroups(rfGroups, side), SideGroups(ext["Arms"], side).Concat(SideGroups(ext["Legs"], side)).Concat(SideGroups(ext["Core"], side)).ToList(), 8, 10, 16);
                Connect("reticulospinal->support:" + side, SideGroups(rfGroups, side), SideGroups(supGroups, side), 8, 10, 16);
                Connect("reticulospinal->flexor:" + side, SideGroups(rfGroups, side), SideGroups(flex["Arms"], side).Concat(SideGroups(flex["Legs"], side)).Concat(SideGroups(flex["Core"], side)).ToList(), 4, 8, 14);
                Connect("proprioceptive->reticulospinal:" + side, SideGroups(propGroups, side), SideGroups(rfGroups, side), 10, 8, 14);
                Connect("proprioceptive->extensor:" + side, SideGroups(propGroups, side), SideGroups(ext["Arms"], side).Concat(SideGroups(ext["Legs"], side)).Concat(SideGroups(ext["Core"], side)).ToList(), 8, 8, 14);
                Connect("proprioceptive->granule:" + side, SideGroups(propGroups, side), SideGroups(grcGroups, side), 8, 6, 12);
                Connect("proprioceptive->olive:" + side, SideGroups(propGroups, side), SideGroups(ioGroups, side), 8, 6, 12);
                Connect("otolith->granule:" + side, SideGroups(otGroups, side), SideGroups(grcGroups, side), 4, 8, 14);
                Connect("canal->granule:" + side, SideGroups(caGroups, side), SideGroups(grcGroups, side), 4, 8, 14);
                Connect("nociceptive->granule:" + side, Regions.SelectMany(region => RegionSide(nociceptors, region, side)).ToList(), SideGroups(grcGroups, side), 4, 6, 12);
                Connect("error->olive:" + side, SideGroups(errGroups, side), SideGroups(ioGroups, side), 8, 8, 14);
                Connect("olive->purkinje:" + side, SideGroups(ioGroups, side), SideGroups(pkjGroups, side), 4, 10, 18);
                // Climbing-fibre collaterals excite the deep nuclei directly.
                // Without this branch the only error path is inhibitory
                // (olive -> Purkinje -> deep nucleus), so a correction command
                // could never appear.
                Connect("olive->deep-nucleus:" + side, SideGroups(ioGroups, side), SideGroups(dcnGroups, side), 6, 8, 14);
                Connect("deep-nucleus->reticulospinal:" + side, SideGroups(dcnGroups, side), SideGroups(rfGroups, side), 8, 10, 16);
                Connect("deep-nucleus->vestibulospinal:" + side, SideGroups(dcnGroups, side), SideGroups(vsGroups, side), 6, 10, 16);
                Connect("deep-nucleus->vestibular-nucleus:" + side, SideGroups(dcnGroups, side), SideGroups(vnGroups, side), 4, 8, 14);
                _ = other;
            }

            // ---- Somatotopic withdrawal ------------------------------------
            foreach (var region in Regions)
            {
                foreach (var side in Sides)
                {
                    var other = side == "L" ? "R" : "L";
                    Connect("nociceptive->wdr:" + region + ":" + side, RegionSide(nociceptors, region, side), RegionSide(wdr, region, side), 10, 10, 18);
                    Connect("wdr->withdrawal:" + region + ":" + side, RegionSide(wdr, region, side), RegionSide(with, region, side), 8, 10, 16);
                    Connect("wdr->crossed-inhibitory:" + region + ":" + side, RegionSide(wdr, region, side), RegionSide(inh, region, side), 8, 8, 14);
                    Connect("withdrawal->flexor:" + region + ":" + side, RegionSide(with, region, side), RegionSide(flex, region, side), 8, 10, 18);
                    Connect("withdrawal->extensor-contralateral:" + region + ":" + side, RegionSide(with, region, side), RegionSide(ext, region, other), 6, 8, 14);
                    Connect("crossed-inhibitory->extensor:" + region + ":" + side, RegionSide(inh, region, side), RegionSide(ext, region, side), 6, 8, 14);
                    Connect("crossed-inhibitory->flexor-contralateral:" + region + ":" + side, RegionSide(inh, region, side), RegionSide(flex, region, other), 6, 8, 14);
                    Connect("crossed-inhibitory->wdr:" + region + ":" + side, RegionSide(inh, region, side), RegionSide(wdr, region, side), 4, 6, 12);
                    Connect("withdrawal->support:" + region + ":" + side, RegionSide(with, region, side), SideGroups(supGroups, side), 4, 6, 12);
                }
            }

            // ---- Cerebellar cortex ----------------------------------------
            foreach (var side in Sides)
            {
                Connect("granule->purkinje:" + side, SideGroups(grcGroups, side), SideGroups(pkjGroups, side), 24, 6, 12);
                Connect("granule->deep-nucleus:" + side, SideGroups(grcGroups, side), SideGroups(dcnGroups, side), 16, 6, 12);
                Connect("granule->golgi:" + side, SideGroups(grcGroups, side), SideGroups(golgiGroups, side), 16, 6, 12);
                Connect("golgi->granule:" + side, SideGroups(golgiGroups, side), SideGroups(grcGroups, side), 4, 6, 12);
                Connect("purkinje->deep-nucleus:" + side, SideGroups(pkjGroups, side), SideGroups(dcnGroups, side), 8, 6, 12);
                Connect("purkinje->vestibular-nucleus:" + side, SideGroups(pkjGroups, side), SideGroups(vnGroups, side), 4, 6, 12);
            }

            // ---- Sensorimotor core wiring ---------------------------------
            // The core is deliberately not a single generic loop. Each of the
            // four regions has a different connectivity contract: the
            // thalamus receives the sensory afferents and gates them through
            // TRN/local inhibition; S1 expands the relay into layer 4, layer
            // 2/3 and local inhibition; M1 turns the S1 representation into a
            // descending command; the basal ganglia compare channels through
            // the direct, indirect and hyperdirect pathways and return a
            // topographic disinhibition to the thalamus.
            int SideIndex(string side) => side == "L" ? 0 : 1;
            int[] Ids(Group group) => group.Ids.ToArray();
            int[] RegionIds(Dictionary<string, Group[]> map, string region, string side) =>
                Ids(map[region][SideIndex(side)]);
            int[] OtherRegions(Dictionary<string, Group[]> map, string region, string side) =>
                Regions.Where(other => other != region).SelectMany(other => Ids(map[other][SideIndex(side)])).ToArray();

            foreach (var region in Regions)
            {
                for (var s = 0; s < Sides.Length; s++)
                {
                    var side = Sides[s];
                    var relay = RegionIds(thalRelay, region, side);
                    var trn = RegionIds(thalTrn, region, side);
                    var thalamicIn = RegionIds(thalIn, region, side);
                    var l4 = RegionIds(s1L4, region, side);
                    var l23 = RegionIds(s1L23, region, side);
                    var corticalIn = RegionIds(s1In, region, side);
                    var upperMotor = RegionIds(m1L23, region, side);
                    var output = RegionIds(m1L5, region, side);
                    var motorIn = RegionIds(m1In, region, side);
                    var d1 = RegionIds(bgD1, region, side);
                    var d2 = RegionIds(bgD2, region, side);
                    var gpe = RegionIds(bgGpe, region, side);
                    var gpi = RegionIds(bgGpi, region, side);
                    var stn = RegionIds(bgStn, region, side);

                    // Thalamic afferents. Nociception and proprioception are
                    // already side-aware; vestibular and cerebellar error are
                    // routed to the head/core channels, where they belong.
                    Connect("nociceptive->thalamus:" + region + ":" + side,
                        RegionSide(nociceptors, region, side), relay, 12, 10, 18);
                    Connect("spinothalamic->thalamus:" + region + ":" + side,
                        RegionSide(wdr, region, side), relay, 6, 8, 14);
                    if (region != "Head")
                    {
                        Connect("proprioceptive->thalamus:" + region + ":" + side,
                            SideGroups(propGroups, side), relay, 10, 10, 18);
                    }

                    if (region == "Head" || region == "Core")
                    {
                        Connect("otolith->thalamus:" + region + ":" + side,
                            SideGroups(otGroups, side), relay, 8, 10, 18);
                        Connect("canal->thalamus:" + region + ":" + side,
                            SideGroups(caGroups, side), relay, 6, 10, 18);
                        Connect("cerebellar-error->thalamus:" + region + ":" + side,
                            SideGroups(errGroups, side), relay, 6, 8, 14);
                    }

                    // Thalamic local circuit. Relay collaterals excite TRN and
                    // the local interneuron; both feed back inhibition. TRN
                    // also inhibits the other topographic channels on the same
                    // side, which is the surround gate of the relay.
                    Connect("thalamic-relay->reticular:" + region + ":" + side, relay, trn, 6, 10, 16);
                    Connect("thalamic-reticular->relay:" + region + ":" + side, trn, relay, 4, 6, 10);
                    Connect("thalamic-relay->interneuron:" + region + ":" + side, relay, thalamicIn, 4, 8, 12);
                    Connect("thalamic-interneuron->relay:" + region + ":" + side, thalamicIn, relay, 4, 6, 10);
                    Connect("thalamic-relay->relay:" + region + ":" + side, relay, relay, 2, 6, 10);
                    Connect("thalamic-reticular->other-relay:" + region + ":" + side,
                        trn, OtherRegions(thalRelay, region, side), 2, 4, 8);

                    // Thalamocortical projection. The same relay drives S1
                    // layer 4 strongly and the motor thalamus (M1 layer 2/3)
                    // more weakly, as the ascending sensory and motor loops do.
                    Connect("thalamus->s1-layer4:" + region + ":" + side, relay, l4, 12, 10, 16);
                    Connect("thalamus->s1-neighbor:" + region + ":" + side,
                        relay, OtherRegions(s1L4, region, side), 2, 4, 8);
                    Connect("thalamus->m1-layer23:" + region + ":" + side, relay, upperMotor, 8, 8, 14);

                    // S1: layer 4 -> layer 2/3 with feed-forward inhibition,
                    // recurrent excitation and lateral inhibition between
                    // adjacent body representations. This is what makes the
                    // map somatotopic rather than a copy of the whole body.
                    Connect("s1-layer4->layer23:" + region + ":" + side, l4, l23, 12, 10, 16);
                    Connect("s1-layer4->inhibitory:" + region + ":" + side, l4, corticalIn, 8, 10, 16);
                    Connect("s1-inhibitory->layer23:" + region + ":" + side, corticalIn, l23, 8, 6, 12);
                    Connect("s1-layer4->layer4:" + region + ":" + side, l4, l4, 2, 6, 10);
                    Connect("s1-layer23->layer23:" + region + ":" + side, l23, l23, 3, 6, 10);
                    Connect("s1-layer23->inhibitory:" + region + ":" + side, l23, corticalIn, 4, 8, 14);
                    Connect("s1-inhibitory->layer4:" + region + ":" + side, corticalIn, l4, 3, 4, 8);
                    Connect("s1-inhibitory->other-layer23:" + region + ":" + side,
                        corticalIn, OtherRegions(s1L23, region, side), 2, 4, 8);

                    // S1 output: top-down corticothalamic feedback, cortico-
                    // striatal projection to both striatal pathways, and the
                    // hyperdirect cortical drive to STN.
                    Connect("s1-layer23->m1-layer23:" + region + ":" + side, l23, upperMotor, 12, 12, 18);
                    Connect("s1-layer23->m1-neighbor:" + region + ":" + side,
                        l23, OtherRegions(m1L23, region, side), 2, 4, 8);
                    Connect("s1-layer23->reticular:" + region + ":" + side, l23, trn, 6, 8, 14);
                    Connect("s1-layer23->other-reticular:" + region + ":" + side,
                        l23, OtherRegions(thalTrn, region, side), 1, 4, 8);
                    Connect("s1-layer23->striatum-d1:" + region + ":" + side, l23, d1, 8, 10, 16);
                    Connect("s1-layer23->striatum-d2:" + region + ":" + side, l23, d2, 8, 10, 16);
                    Connect("s1-layer23->stn:" + region + ":" + side, l23, stn, 4, 8, 14);

                    // M1: upper motor neurons drive layer 5 output through
                    // local inhibition. Layer 5 is the only cortical source of
                    // the descending command in this module.
                    Connect("m1-layer23->layer5:" + region + ":" + side, upperMotor, output, 12, 12, 18);
                    Connect("m1-layer23->inhibitory:" + region + ":" + side, upperMotor, motorIn, 8, 10, 16);
                    Connect("m1-inhibitory->layer5:" + region + ":" + side, motorIn, output, 8, 6, 12);
                    Connect("m1-layer5->layer23:" + region + ":" + side, output, upperMotor, 3, 6, 10);
                    Connect("m1-layer5->inhibitory:" + region + ":" + side, output, motorIn, 3, 8, 14);
                    Connect("m1-layer5->layer5:" + region + ":" + side, output, output, 3, 6, 10);
                    Connect("m1-layer23->layer23:" + region + ":" + side, upperMotor, upperMotor, 3, 6, 10);

                    // Descending cortical command. The cortical output reaches the
                    // brainstem reticulospinal and vestibulospinal tracts and the
                    // support population; it does not directly drive the spinal
                    // flexor/extensor/withdrawal reflex arcs, which stay owned by
                    // their own sensory circuits. This keeps the cortical channel
                    // from masquerading as a spinal reflex.
                    Connect("m1-layer5->support:" + region + ":" + side, output, SideGroups(supGroups, side), 2, 4, 8);
                    Connect("m1-layer5->reticulospinal:" + region + ":" + side, output, SideGroups(rfGroups, side), 2, 4, 8);
                    Connect("m1-layer5->vestibulospinal:" + region + ":" + side, output, SideGroups(vsGroups, side), 2, 4, 8);

                    // Corticostriatal and hyperdirect cortical projections.
                    Connect("m1-layer5->striatum-d1:" + region + ":" + side, output, d1, 6, 10, 16);
                    Connect("m1-layer5->striatum-d2:" + region + ":" + side, output, d2, 6, 10, 16);
                    Connect("m1-layer5->stn:" + region + ":" + side, output, stn, 4, 8, 14);
                    Connect("m1-layer5->reticular:" + region + ":" + side, output, trn, 4, 8, 14);

                    // Basal ganglia. D1 inhibits the same GPi channel; D2
                    // inhibits GPe, which releases STN. STN excites the same
                    // GPi and, diffusely, the GPi of the competing channels.
                    // GPi returns a strong topographic inhibition to the
                    // thalamus: the selected channel is disinhibited, its
                    // competitors are gated.
                    Connect("striatum-d1->gpi:" + region + ":" + side, d1, gpi, 12, 12, 18);
                    Connect("striatum-d2->gpe:" + region + ":" + side, d2, gpe, 10, 10, 16);
                    Connect("gpe->stn:" + region + ":" + side, gpe, stn, 8, 6, 12);
                    Connect("gpe->gpi:" + region + ":" + side, gpe, gpi, 8, 6, 12);
                    Connect("stn->gpi:" + region + ":" + side, stn, gpi, 8, 10, 16);
                    Connect("stn->other-gpi:" + region + ":" + side,
                        stn, OtherRegions(bgGpi, region, side), 4, 6, 12);
                    Connect("stn->gpe:" + region + ":" + side, stn, gpe, 6, 8, 14);
                    Connect("gpi->thalamus:" + region + ":" + side, gpi, relay, 12, 12, 18);
                }
            }

            // Dopamine burst and dip are separate spiking channels. A burst
            // biases the direct pathway; a dip releases the indirect pathway.
            // The adapter never decides which one wins: the striatal tissue
            // does, through the D1/D2 populations above.
            for (var s = 0; s < Sides.Length; s++)
            {
                var side = Sides[s];
                var d1 = Regions.SelectMany(region => Ids(bgD1[region][s])).ToList();
                var d2 = Regions.SelectMany(region => Ids(bgD2[region][s])).ToList();
                Connect("dopamine-burst->striatum-d1:" + side, Ids(daBurst[s]), d1, 6, 8, 14);
                Connect("dopamine-dip->striatum-d2:" + side, Ids(daDip[s]), d2, 6, 8, 14);
            }

            // ---- Human cortex wiring --------------------------------------
            // The cortex is wired as a chain of distinct computations:
            //   cues -> PPC (sensorimotor transform) -> PM programs -> M1
            //         -> PFC (goal competition) ----^
            //         -> pain cortex -> ARAS inhibition (collapse)
            //         -> hippocampus (familiar cue -> approach)
            //         -> amygdala (threat -> avoid/panic)
            int[] GroupIds(Dictionary<string, Group[]> map, string key, int sideIndex) => Ids(map[key][sideIndex]);
            int[] PfcPy(string goal, int sideIndex) => GroupIds(pfcPy, goal, sideIndex);
            int[] PfcIn(string goal, int sideIndex) => GroupIds(pfcIn, goal, sideIndex);
            int[] PfcWm(string goal, int sideIndex) => GroupIds(pfcWm, goal, sideIndex);
            int[] PmPy(string program, int sideIndex) => GroupIds(pmPy, program, sideIndex);
            int[] PmIn(string program, int sideIndex) => GroupIds(pmIn, program, sideIndex);
            int[] PmOut(string program, int sideIndex) => GroupIds(pmOut, program, sideIndex);
            int[] M1Flex(string region, int sideIndex) => GroupIds(m1Flex, region, sideIndex);
            int[] M1Ext(string region, int sideIndex) => GroupIds(m1Ext, region, sideIndex);

            var jaGroups = new Dictionary<string, List<Group>>(StringComparer.Ordinal);
            foreach (var region in Regions) jaGroups[region] = [];
            foreach (var group in build.Groups)
            {
                if (!group.Type.StartsWith("HM_JA_", StringComparison.Ordinal)) continue;
                var parts = group.Type.Split('_');
                if (parts.Length >= 3 && Regions.Contains(parts[2])) jaGroups[parts[2]].Add(group);
            }

            foreach (var side in Sides)
            {
                var s = SideIndex(side);
                var person = SideGroups(T("HM_VIS_PERSON_T1_L", "HM_VIS_PERSON_T1_R", "HM_VIS_PERSON_T2_L", "HM_VIS_PERSON_T2_R"), side);
                var cliff = SideGroups(T("HM_VIS_CLIFF_T1_L", "HM_VIS_CLIFF_T1_R", "HM_VIS_CLIFF_T2_L", "HM_VIS_CLIFF_T2_R"), side);
                var projectile = SideGroups(T("HM_VIS_PROJ_T1_L", "HM_VIS_PROJ_T1_R", "HM_VIS_PROJ_T2_L", "HM_VIS_PROJ_T2_R"), side);
                var objectCue = SideGroups(T("HM_VIS_OBJ_T1_L", "HM_VIS_OBJ_T1_R", "HM_VIS_OBJ_T2_L", "HM_VIS_OBJ_T2_R"), side);
                var grip = SideGroups(T("HM_GRIP_T1_L", "HM_GRIP_T1_R"), side);
                var nociceptiveSide = Regions.SelectMany(region => RegionSide(nociceptors, region, side)).ToList();

                // Arousal: sensory afferents wake the cortex; the pain cortex
                // output can switch it off again (the collapse path).
                Connect("vestibular->aras:" + side, SideGroups(otGroups.Concat(caGroups).ToList(), side), Ids(aras[s]), 6, 8, 14);
                Connect("proprioceptive->aras:" + side, SideGroups(propGroups, side), Ids(aras[s]), 8, 8, 14);
                Connect("aras-inhibitory->aras:" + side, Ids(arasIn[s]), Ids(aras[s]), 12, 10, 16);
                Connect("aras-inhibitory->aras-inhibitory:" + side, Ids(arasIn[s]), Ids(arasIn[s]), 2, 4, 8);
                Connect("insular-output->aras-inhibitory:" + side, Ids(insOut[s]), Ids(arasIn[s]), 12, 12, 18);
                Connect("aras->prefrontal:" + side, Ids(aras[s]), Goals.SelectMany(goal => PfcPy(goal, s)).ToList(), 4, 6, 12);
                Connect("aras->premotor:" + side, Ids(aras[s]), Programs.SelectMany(program => PmPy(program, s)).ToList(), 4, 6, 12);
                Connect("aras->m1:" + side, Ids(aras[s]), Regions.SelectMany(region => RegionIds(m1L5, region, side)).ToList(), 4, 6, 10);

                // Pain cortex: nociception converges; the output triggers
                // stagger/panic and, past a threshold, collapses arousal.
                Connect("nociceptive->insular:" + side, nociceptiveSide, Ids(insPy[s]), 12, 10, 18);
                Connect("insular-pyramidal->inhibitory:" + side, Ids(insPy[s]), Ids(insIn[s]), 6, 10, 16);
                Connect("insular-inhibitory->pyramidal:" + side, Ids(insIn[s]), Ids(insPy[s]), 4, 6, 10);
                Connect("insular-pyramidal->output:" + side, Ids(insPy[s]), Ids(insOut[s]), 10, 10, 16);
                Connect("insular-inhibitory->output:" + side, Ids(insIn[s]), Ids(insOut[s]), 6, 6, 12);
                Connect("insular-output->stagger:" + side, Ids(insOut[s]), PmPy("STAGGER", s), 6, 10, 16);
                Connect("insular-output->panic-goal:" + side, Ids(insOut[s]), PfcPy("PANIC", s), 6, 10, 16);
                Connect("insular-output->amygdala:" + side, Ids(insOut[s]), Ids(amLa[s]), 4, 8, 14);
                Connect("insular-output->walk-inhibitory:" + side, Ids(insOut[s]), PmIn("WALK", s), 4, 8, 14);

                // PFC goal competition: each goal excites its own working
                // memory ring and inhibits the competing goals.
                Connect("person->pfc-approach:" + side, person, PfcPy("APPROACH", s), 6, 8, 14);
                Connect("object->pfc-approach:" + side, objectCue, PfcPy("APPROACH", s), 6, 8, 14);
                Connect("cliff->pfc-avoid:" + side, cliff, PfcPy("AVOID", s), 8, 8, 14);
                Connect("projectile->pfc-avoid:" + side, projectile, PfcPy("AVOID", s), 8, 8, 14);
                foreach (var goal in Goals)
                {
                    Connect("pfc-pyramid->wm:" + goal + ":" + side, PfcPy(goal, s), PfcWm(goal, s), 8, 10, 16);
                    Connect("pfc-wm->pyramid:" + goal + ":" + side, PfcWm(goal, s), PfcPy(goal, s), 6, 8, 14);
                    Connect("pfc-wm->wm:" + goal + ":" + side, PfcWm(goal, s), PfcWm(goal, s), 4, 6, 10);
                    Connect("pfc-pyramid->inhibitory:" + goal + ":" + side, PfcPy(goal, s), PfcIn(goal, s), 4, 8, 14);
                    Connect("pfc-inhibitory->pyramid:" + goal + ":" + side, PfcIn(goal, s), PfcPy(goal, s), 4, 6, 10);
                    Connect("pfc-pyramid->other-goal-inhibitory:" + goal + ":" + side,
                        PfcPy(goal, s), Goals.Where(other => other != goal).SelectMany(other => PfcIn(other, s)).ToList(), 2, 4, 8);
                }

                // Goal -> program mapping. Approach walks, avoid backs off,
                // panic thrashes, rest suppresses the movement programs.
                Connect("pfc-approach->walk:" + side, PfcWm("APPROACH", s), PmPy("WALK", s), 8, 10, 16);
                Connect("pfc-avoid->backoff:" + side, PfcWm("AVOID", s), PmPy("BACKOFF", s), 8, 10, 16);
                Connect("pfc-panic->thrash:" + side, PfcWm("PANIC", s), PmPy("THRASH", s), 8, 10, 16);
                Connect("pfc-rest->program-inhibitory:" + side, PfcWm("REST", s),
                    Programs.SelectMany(program => PmIn(program, s)).ToList(), 2, 4, 8);

                // PPC: the sensorimotor transform. Approach cues (person,
                // object) drive the FRONT channel -> walk. The cliff drives
                // BACK -> back off. A projectile drives the contralateral
                // direction channel, so a threat on the left steps right and
                // vice versa. The pyramidal layer integrates salience; local
                // inhibition keeps the direction map sparse.
                Connect("person->ppc:" + side, person, Ids(ppcPy[s]), 10, 10, 16);
                Connect("cliff->ppc:" + side, cliff, Ids(ppcPy[s]), 8, 8, 14);
                Connect("projectile->ppc:" + side, projectile, Ids(ppcPy[s]), 8, 8, 14);
                Connect("object->ppc:" + side, objectCue, Ids(ppcPy[s]), 8, 8, 14);
                Connect("ppc-pyramidal->inhibitory:" + side, Ids(ppcPy[s]), Ids(ppcIn[s]), 4, 8, 14);
                Connect("ppc-inhibitory->pyramidal:" + side, Ids(ppcIn[s]), Ids(ppcPy[s]), 4, 6, 10);
                Connect("ppc-pyramidal->front:" + side, Ids(ppcPy[s]), Ids(ppcOut["FRONT"][s]), 4, 8, 14);
                Connect("person->ppc-front:" + side, person, Ids(ppcOut["FRONT"][s]), 8, 10, 16);
                Connect("object->ppc-front:" + side, objectCue, Ids(ppcOut["FRONT"][s]), 8, 10, 16);
                Connect("cliff->ppc-back:" + side, cliff, Ids(ppcOut["BACK"][s]), 8, 10, 16);
                Connect("projectile->ppc-contralateral:" + side, projectile,
                    Ids(ppcOut[side == "L" ? "RIGHT" : "LEFT"][s]), 8, 10, 16);
                Connect("ppc-left->dodge-left:" + side, Ids(ppcOut["LEFT"][s]), PmPy("DODGE_L", s), 8, 10, 16);
                Connect("ppc-right->dodge-right:" + side, Ids(ppcOut["RIGHT"][s]), PmPy("DODGE_R", s), 8, 10, 16);
                Connect("ppc-back->backoff:" + side, Ids(ppcOut["BACK"][s]), PmPy("BACKOFF", s), 8, 10, 16);
                Connect("ppc-front->walk:" + side, Ids(ppcOut["FRONT"][s]), PmPy("WALK", s), 8, 10, 16);

                // PM programs: local excitation/inhibition and winner-take-all
                // across programs.
                foreach (var program in Programs)
                {
                    Connect("pm-pyramid->output:" + program + ":" + side, PmPy(program, s), PmOut(program, s), 8, 10, 16);
                    Connect("pm-pyramid->inhibitory:" + program + ":" + side, PmPy(program, s), PmIn(program, s), 4, 8, 14);
                    Connect("pm-inhibitory->output:" + program + ":" + side, PmIn(program, s), PmOut(program, s), 6, 6, 12);
                    Connect("pm-output->output:" + program + ":" + side, PmOut(program, s), PmOut(program, s), 2, 6, 10);
                    Connect("pm-output->inhibitory:" + program + ":" + side, PmOut(program, s), PmIn(program, s), 2, 6, 10);
                    Connect("pm-output->other-program-inhibitory:" + program + ":" + side,
                        PmOut(program, s), Programs.Where(other => other != program).SelectMany(other => PmIn(other, s)).ToList(), 2, 4, 8);
                }

                // Program -> enhanced M1 antagonist split. Walk and thrash
                // recruit both sides of the legs/arms; dodge is lateralized;
                // crouch flexes the core; kick extends the legs; back off and
                // stagger produce the corresponding limb requests.
                Connect("pm-walk->m1-legs:" + side, PmOut("WALK", s),
                    M1Flex("Legs", s).Concat(M1Ext("Legs", s)).ToArray(), 4, 8, 14);
                Connect("pm-dodge-left->m1:" + side, PmOut("DODGE_L", s),
                    M1Flex("Arms", s).Concat(M1Ext("Legs", s)).ToArray(), 4, 8, 14);
                Connect("pm-dodge-right->m1:" + side, PmOut("DODGE_R", s),
                    M1Flex("Arms", s).Concat(M1Ext("Legs", s)).ToArray(), 4, 8, 14);
                Connect("pm-crouch->m1-core:" + side, PmOut("CROUCH", s), M1Flex("Core", s), 4, 8, 12);
                Connect("pm-kick->m1-legs-ext:" + side, PmOut("KICK", s), M1Ext("Legs", s), 4, 8, 12);
                Connect("pm-thrash->m1-arms:" + side, PmOut("THRASH", s),
                    M1Flex("Arms", s).Concat(M1Ext("Arms", s)).ToArray(), 6, 10, 16);
                Connect("pm-thrash->m1-legs:" + side, PmOut("THRASH", s),
                    M1Flex("Legs", s).Concat(M1Ext("Legs", s)).ToArray(), 6, 10, 16);
                Connect("pm-backoff->m1-legs:" + side, PmOut("BACKOFF", s),
                    M1Flex("Legs", s).Concat(M1Ext("Legs", s)).ToArray(), 4, 8, 14);
                Connect("pm-stagger->m1-core:" + side, PmOut("STAGGER", s), M1Flex("Core", s), 3, 6, 10);
                Connect("pm-stagger->m1-arms:" + side, PmOut("STAGGER", s), M1Flex("Arms", s), 2, 6, 10);

                // Enhanced M1 -> spinal motor populations. The antagonist
                // split reaches the existing flexor/extensor arcs, so the
                // decoded limb direction is a population vector, not a
                // scripted joint angle.
                foreach (var region in Regions)
                {
                    Connect("m1-flex->spinal-flexor:" + region + ":" + side, M1Flex(region, s), RegionSide(flex, region, side), 6, 10, 16);
                    Connect("m1-ext->spinal-extensor:" + region + ":" + side, M1Ext(region, s), RegionSide(ext, region, side), 6, 10, 16);
                    Connect("m1-layer5->cortical-flexor:" + region + ":" + side, RegionIds(m1L5, region, side), M1Flex(region, s), 6, 8, 14);
                    Connect("m1-layer5->cortical-extensor:" + region + ":" + side, RegionIds(m1L5, region, side), M1Ext(region, s), 6, 8, 14);
                }

                // Joint-angle afferents reach the matching S1 channel, so the
                // somatosensory cortex has a real somatotopic body map.
                foreach (var region in Regions)
                {
                    Connect("joint-angle->s1:" + region + ":" + side,
                        SideGroups(jaGroups[region], side), RegionIds(s1L4, region, side), 8, 10, 16);
                    Connect("grip->s1-arms:" + side, grip, RegionIds(s1L4, "Arms", side), 4, 8, 12);
                }

                // Hippocampus: DG -> CA3 -> CA1. Familiar cues draw approach;
                // the recurrent CA3 attractor completes partial patterns.
                Connect("person->dg:" + side, person, Ids(hcDg[s]), 8, 8, 14);
                Connect("object->dg:" + side, objectCue, Ids(hcDg[s]), 8, 8, 14);
                Connect("dg->ca3:" + side, Ids(hcDg[s]), Ids(hcCa3[s]), 6, 10, 16);
                Connect("ca3->ca3:" + side, Ids(hcCa3[s]), Ids(hcCa3[s]), 8, 6, 12);
                Connect("ca3->ca1:" + side, Ids(hcCa3[s]), Ids(hcCa1[s]), 6, 10, 16);
                Connect("dg->hc-inhibitory:" + side, Ids(hcDg[s]), Ids(hcIn[s]), 4, 8, 12);
                Connect("hc-inhibitory->dg:" + side, Ids(hcIn[s]), Ids(hcDg[s]), 4, 6, 10);
                Connect("ca3->hc-inhibitory:" + side, Ids(hcCa3[s]), Ids(hcIn[s]), 4, 8, 12);
                Connect("ca1->pfc-approach:" + side, Ids(hcCa1[s]), PfcPy("APPROACH", s), 6, 8, 14);
                Connect("ca1->amygdala:" + side, Ids(hcCa1[s]), Ids(amLa[s]), 4, 8, 12);

                // Amygdala: lateral -> central; the central nucleus drives the
                // avoid/panic goals and the crouch (freeze) program.
                Connect("threat->lateral-amygdala:" + side, nociceptiveSide.Concat(projectile).ToList(), Ids(amLa[s]), 8, 8, 14);
                Connect("lateral->central:" + side, Ids(amLa[s]), Ids(amCe[s]), 6, 10, 16);
                Connect("lateral->amygdala-inhibitory:" + side, Ids(amLa[s]), Ids(amIn[s]), 4, 8, 14);
                Connect("amygdala-inhibitory->central:" + side, Ids(amIn[s]), Ids(amCe[s]), 4, 6, 10);
                Connect("central->central:" + side, Ids(amCe[s]), Ids(amCe[s]), 2, 6, 10);
                Connect("central->pfc-avoid:" + side, Ids(amCe[s]), PfcPy("AVOID", s), 6, 10, 16);
                Connect("central->pfc-panic:" + side, Ids(amCe[s]), PfcPy("PANIC", s), 4, 8, 14);
                Connect("central->crouch:" + side, Ids(amCe[s]), PmPy("CROUCH", s), 4, 8, 14);

                // Drowning: water pressure drives the panic goal and the
                // thrash program; the inhibitory hypoxia channel silences
                // them again (panic -> exhaustion -> still). Hypoxia arrives
                // in the same phase as the pressure, so the suppression
                // lands on the same integration tick as the excitation.
                Connect("submerge->pfc-panic:" + side, SideGroups(subGroups, side), PfcPy("PANIC", s), 8, 10, 16);
                Connect("submerge->thrash:" + side, SideGroups(subGroups, side), PmPy("THRASH", s), 8, 10, 16);
                Connect("submerge->lateral-amygdala:" + side, SideGroups(subGroups, side), Ids(amLa[s]), 6, 8, 14);
                Connect("hypoxia->thrash:" + side, SideGroups(hypGroups, side), PmPy("THRASH", s), 14, 16, 22);
                Connect("hypoxia->thrash-output:" + side, SideGroups(hypGroups, side), PmOut("THRASH", s), 10, 12, 18);
                Connect("hypoxia->panic-goal:" + side, SideGroups(hypGroups, side), PfcPy("PANIC", s), 10, 12, 18);
            }

            // ---- Water, sensory cortices and the swim half-centre -------
            // Appended after all existing wiring so every previously generated
            // edge keeps its index. The brainstem and cortical blocks above
            // remain untouched.
            foreach (var side in Sides)
            {
                var s = SideIndex(side);
                var other = side == "L" ? "R" : "L";
                var so = SideIndex(other);

                var person = SideGroups(T("HM_VIS_PERSON_T1_L", "HM_VIS_PERSON_T1_R", "HM_VIS_PERSON_T2_L", "HM_VIS_PERSON_T2_R"), side);
                var cliff = SideGroups(T("HM_VIS_CLIFF_T1_L", "HM_VIS_CLIFF_T1_R", "HM_VIS_CLIFF_T2_L", "HM_VIS_CLIFF_T2_R"), side);
                var projectile = SideGroups(T("HM_VIS_PROJ_T1_L", "HM_VIS_PROJ_T1_R", "HM_VIS_PROJ_T2_L", "HM_VIS_PROJ_T2_R"), side);
                var objectCue = SideGroups(T("HM_VIS_OBJ_T1_L", "HM_VIS_OBJ_T1_R", "HM_VIS_OBJ_T2_L", "HM_VIS_OBJ_T2_R"), side);
                var visualCues = person.Concat(cliff).Concat(projectile).Concat(objectCue).ToList();
                var audition = SideGroups(T("HM_AUD_LOW_T1_L", "HM_AUD_LOW_T1_R", "HM_AUD_LOW_T2_L", "HM_AUD_LOW_T2_R",
                    "HM_AUD_HIGH_T1_L", "HM_AUD_HIGH_T1_R", "HM_AUD_HIGH_T2_L", "HM_AUD_HIGH_T2_R"), side);
                var depth = SideGroups(T("HM_WDEPTH_T1_L", "HM_WDEPTH_T1_R", "HM_WDEPTH_T2_L", "HM_WDEPTH_T2_R"), side);
                var surface = SideGroups(T("HM_WSURF_T1_L", "HM_WSURF_T1_R", "HM_WSURF_T2_L", "HM_WSURF_T2_R"), side);

                // V1: thalamic/retinal input -> L4 -> L2/3 -> association.
                // Feed-forward excitation and local inhibition form a
                // canonical column; L2/3 is the only output stage.
                Connect("visual->v1-l4:" + side, visualCues, Ids(v1L4[s]), 12, 10, 18);
                Connect("v1-l4->v1-l23:" + side, Ids(v1L4[s]), Ids(v1L23[s]), 12, 10, 16);
                Connect("v1-l23->v1-in:" + side, Ids(v1L23[s]), Ids(v1In[s]), 6, 10, 16);
                Connect("v1-in->v1-l4:" + side, Ids(v1In[s]), Ids(v1L4[s]), 4, 6, 12);
                Connect("v1-in->v1-l23:" + side, Ids(v1In[s]), Ids(v1L23[s]), 4, 6, 12);
                Connect("v1-l4->v1-l4:" + side, Ids(v1L4[s]), Ids(v1L4[s]), 2, 6, 10);
                Connect("v1-l23->v1-l23:" + side, Ids(v1L23[s]), Ids(v1L23[s]), 3, 6, 10);
                Connect("v1-l23->ppc:" + side, Ids(v1L23[s]), Ids(ppcPy[s]), 8, 10, 16);
                Connect("v1-l23->amygdala:" + side, Ids(v1L23[s]), Ids(amLa[s]), 4, 8, 14);

                // A1: the same canonical column for the low/high spectrum.
                Connect("audition->a1-l4:" + side, audition, Ids(a1L4[s]), 12, 10, 18);
                Connect("a1-l4->a1-l23:" + side, Ids(a1L4[s]), Ids(a1L23[s]), 12, 10, 16);
                Connect("a1-l23->a1-in:" + side, Ids(a1L23[s]), Ids(a1In[s]), 6, 10, 16);
                Connect("a1-in->a1-l4:" + side, Ids(a1In[s]), Ids(a1L4[s]), 4, 6, 12);
                Connect("a1-in->a1-l23:" + side, Ids(a1In[s]), Ids(a1L23[s]), 4, 6, 12);
                Connect("a1-l4->a1-l4:" + side, Ids(a1L4[s]), Ids(a1L4[s]), 2, 6, 10);
                Connect("a1-l23->a1-l23:" + side, Ids(a1L23[s]), Ids(a1L23[s]), 3, 6, 10);
                Connect("a1-l23->ppc:" + side, Ids(a1L23[s]), Ids(ppcPy[s]), 8, 10, 16);
                Connect("a1-l23->amygdala:" + side, Ids(a1L23[s]), Ids(amLa[s]), 4, 8, 14);

                // SMA: selected premotor programs recruit a sequence stage
                // that projects to M1 and to the swim half-centre.
                Connect("premotor->sma:" + side, Programs.SelectMany(program => PmOut(program, s)).ToList(), Ids(smaL23[s]), 8, 10, 16);
                Connect("sma-l23->sma-in:" + side, Ids(smaL23[s]), Ids(smaIn[s]), 6, 10, 16);
                Connect("sma-in->sma-l23:" + side, Ids(smaIn[s]), Ids(smaL23[s]), 4, 8, 12);
                Connect("sma-l23->sma-l23:" + side, Ids(smaL23[s]), Ids(smaL23[s]), 3, 6, 10);
                Connect("sma-l23->sma-out:" + side, Ids(smaL23[s]), Ids(smaOut[s]), 8, 12, 18);
                Connect("sma-out->m1:" + side, Ids(smaOut[s]), Regions.SelectMany(region => RegionIds(m1L5, region, side)).ToList(), 8, 10, 16);
                Connect("sma-out->swim-e:" + side, Ids(smaOut[s]), Ids(swimE[s]), 4, 8, 14);

                // Hypothalamic air hunger: depth, surface and hypoxia
                // converge on the air pool, which excites SWIM and (through
                // the panic path) THRASH. The local inhibitory cell keeps the
                // pool from latching.
                Connect("water-depth->hypothalamus:" + side, depth, Ids(hypAir[s]), 12, 12, 20);
                Connect("surface->hypothalamus:" + side, surface, Ids(hypAir[s]), 8, 10, 16);
                Connect("hypoxia->hypothalamus:" + side, SideGroups(hypGroups, side), Ids(hypAir[s]), 12, 14, 20);
                Connect("hypothalamus-air->hypothalamus-in:" + side, Ids(hypAir[s]), Ids(hypIn[s]), 4, 8, 12);
                Connect("hypothalamus-in->hypothalamus-air:" + side, Ids(hypIn[s]), Ids(hypAir[s]), 6, 8, 12);
                Connect("hypothalamus-air->swim:" + side, Ids(hypAir[s]), PmPy("SWIM", s), 8, 12, 18);
                Connect("hypothalamus-air->thrash:" + side, Ids(hypAir[s]), PmPy("THRASH", s), 4, 8, 14);
                Connect("hypothalamus-air->aras:" + side, Ids(hypAir[s]), Ids(aras[s]), 6, 8, 14);

                // Spinal swim half-centre. One E/I relaxation oscillator per
                // side; the flex output pool fires during the E burst and is
                // gated by the inhibitory pool, the extend output pool is
                // tonically driven and gated by the same inhibitory pool, so
                // the two phases alternate between flex and extend. The
                // alternation comes from the circuit, not from a stroke clock.
                Connect("swim-drive->swim-e:" + side, PmOut("SWIM", s), Ids(swimE[s]), 6, 4, 6);
                Connect("swim-e->swim-e:" + side, Ids(swimE[s]), Ids(swimE[s]), 2, 1, 2);
                Connect("swim-e->swim-i:" + side, Ids(swimE[s]), Ids(swimI[s]), 8, 8, 12);
                Connect("swim-i->swim-e:" + side, Ids(swimI[s]), Ids(swimE[s]), 8, 20, 26);
                Connect("swim-e->flex:" + side, Ids(swimE[s]), Ids(swimFlexOut[s]), 8, 10, 14);
                Connect("swim-i->flex-gate:" + side, Ids(swimI[s]), Ids(swimFlexOut[s]), 8, 16, 22);
                Connect("pm->extend:" + side, PmOut("SWIM", s), Ids(swimExtOut[s]), 2, 10, 14);
                Connect("swim-i->extend-gate:" + side, Ids(swimI[s]), Ids(swimExtOut[s]), 8, 16, 22);
                Connect("flex->m1:" + side, Ids(swimFlexOut[s]),
                    Regions.SelectMany(region => RegionIds(m1L5, region, side)).ToList(), 4, 8, 14);
                Connect("extend->m1:" + side, Ids(swimExtOut[s]),
                    Regions.SelectMany(region => RegionIds(m1L5, region, side)).ToList(), 4, 8, 14);

                // Insula: interoceptive association cortex. Pain, taste, temperature
                // and hypoxia converge on the input sheet; L2/3 associates them
                // and projects to the amygdala (valence), hypothalamus (homeostasis)
                // and ARAS (arousal). The local inhibitory cell keeps the
                // representation sparse.
                var painAff = SideGroups(Regions.SelectMany(region => T(
                    "HM_NOC_" + region + "_T1_L", "HM_NOC_" + region + "_T1_R",
                    "HM_NOC_" + region + "_T2_L", "HM_NOC_" + region + "_T2_R",
                    "HM_NOC_" + region + "_T3_L", "HM_NOC_" + region + "_T3_R")).ToArray(), side);
                var tasteAff = SideGroups(T("HM_PROP_LOAD_T1_L", "HM_PROP_LOAD_T1_R", "HM_PROP_LOAD_T2_L", "HM_PROP_LOAD_T2_R"), side);
                var tempAff = SideGroups(T("HM_PROP_POSITION_T1_L", "HM_PROP_POSITION_T1_R", "HM_PROP_POSITION_T2_L", "HM_PROP_POSITION_T2_R"), side);
                var hypoxAff = SideGroups(T("HM_HYP_T1_L", "HM_HYP_T1_R", "HM_HYP_T2_L", "HM_HYP_T2_R",
                    "HM_SUB_T1_L", "HM_SUB_T1_R"), side);
                var intero = painAff.Concat(tasteAff).Concat(tempAff).Concat(hypoxAff).ToList();
                Connect("intero->insula-in:" + side, intero, Ids(insulaIn[s]), 12, 10, 18);
                Connect("insula-in->insula-l23:" + side, Ids(insulaIn[s]), Ids(insulaL23[s]), 12, 10, 16);
                Connect("insula-l23->insula-inh:" + side, Ids(insulaL23[s]), Ids(insulaInh[s]), 6, 10, 16);
                Connect("insula-inh->insula-in:" + side, Ids(insulaInh[s]), Ids(insulaIn[s]), 4, 6, 12);
                Connect("insula-inh->insula-l23:" + side, Ids(insulaInh[s]), Ids(insulaL23[s]), 4, 6, 12);
                Connect("insula-in->insula-in:" + side, Ids(insulaIn[s]), Ids(insulaIn[s]), 2, 6, 10);
                Connect("insula-l23->insula-l23:" + side, Ids(insulaL23[s]), Ids(insulaL23[s]), 3, 6, 10);
                Connect("insula-l23->amygdala:" + side, Ids(insulaL23[s]), Ids(amLa[s]), 6, 8, 14);
                Connect("insula-l23->hypothalamus:" + side, Ids(insulaL23[s]), Ids(hypAir[s]), 4, 8, 14);
                Connect("insula-l23->aras:" + side, Ids(insulaL23[s]), Ids(aras[s]), 6, 8, 14);
                Connect("insula-l23->pfc-avoid:" + side, Ids(insulaL23[s]), PfcPy("AVOID", s), 4, 8, 14);

                // Working memory: a recurrent hold pool keeps the last
                // salient input active across ticks. The input gate selects
                // person/cliff/projectile/auditory cues; the hold pool
                // sustains them via recurrence; the output pool feeds the
                // prefrontal goals and ARAS, so decisions can use recent
                // context instead of only the current frame.
                var salient = SideGroups(T("HM_VIS_PERSON_T1_L", "HM_VIS_PERSON_T1_R", "HM_VIS_PERSON_T2_L", "HM_VIS_PERSON_T2_R",
                    "HM_VIS_CLIFF_T1_L", "HM_VIS_CLIFF_T1_R", "HM_VIS_CLIFF_T2_L", "HM_VIS_CLIFF_T2_R",
                    "HM_VIS_PROJ_T1_L", "HM_VIS_PROJ_T1_R", "HM_VIS_PROJ_T2_L", "HM_VIS_PROJ_T2_R"), side)
                    .Concat(SideGroups(T("HM_AUD_LOW_T1_L", "HM_AUD_LOW_T1_R", "HM_AUD_LOW_T2_L", "HM_AUD_LOW_T2_R",
                        "HM_AUD_HIGH_T1_L", "HM_AUD_HIGH_T1_R", "HM_AUD_HIGH_T2_L", "HM_AUD_HIGH_T2_R"), side)).ToList();
                Connect("salient->wm-in:" + side, salient, Ids(wmIn[s]), 8, 10, 16);
                Connect("wm-in->wm-hold:" + side, Ids(wmIn[s]), Ids(wmHold[s]), 8, 10, 16);
                Connect("wm-hold->wm-hold:" + side, Ids(wmHold[s]), Ids(wmHold[s]), 4, 8, 14);
                Connect("wm-hold->wm-out:" + side, Ids(wmHold[s]), Ids(wmOut[s]), 8, 10, 16);
                Connect("wm-out->pfc-approach:" + side, Ids(wmOut[s]), PfcPy("APPROACH", s), 4, 6, 12);
                Connect("wm-out->pfc-avoid:" + side, Ids(wmOut[s]), PfcPy("AVOID", s), 4, 6, 12);
                Connect("wm-out->aras:" + side, Ids(wmOut[s]), Ids(aras[s]), 4, 6, 12);

                // Cerebellum: efference-copy comparator. The motor command
                // (efference copy) and the proprioceptive feedback converge on
                // the compare pool; the difference drives a correction signal
                // that feeds back to M1 and ARAS. This is forward-model
                // correction, not a scripted movement.
                var efference = Regions.SelectMany(region => RegionIds(m1L5, region, side)).ToList();
                var proprio = SideGroups(T("HM_PROP_POSITION_T1_L", "HM_PROP_POSITION_T1_R", "HM_PROP_POSITION_T2_L", "HM_PROP_POSITION_T2_R",
                    "HM_PROP_MOTION_T1_L", "HM_PROP_MOTION_T1_R", "HM_PROP_MOTION_T2_L", "HM_PROP_MOTION_T2_R",
                    "HM_PROP_LOAD_T1_L", "HM_PROP_LOAD_T1_R", "HM_PROP_LOAD_T2_L", "HM_PROP_LOAD_T2_R"), side);
                var cbErr = SideGroups(T("HM_ERR_T1_L", "HM_ERR_T1_R", "HM_ERR_T2_L", "HM_ERR_T2_R"), side);
                Connect("efference->cb-in:" + side, efference, Ids(cbIn[s]), 2, 4, 8);
                Connect("proprio->cb-in:" + side, proprio, Ids(cbIn[s]), 2, 4, 8);
                Connect("cberr->cb-in:" + side, cbErr, Ids(cbIn[s]), 2, 4, 8);
                Connect("cb-in->cb-cmp:" + side, Ids(cbIn[s]), Ids(cbCompare[s]), 4, 6, 10);
                Connect("cb-cmp->cb-cmp:" + side, Ids(cbCompare[s]), Ids(cbCompare[s]), 2, 4, 8);
                Connect("cb-cmp->cb-out:" + side, Ids(cbCompare[s]), Ids(cbOut[s]), 4, 6, 10);
                Connect("cb-out->m1:" + side, Ids(cbOut[s]), Regions.SelectMany(region => RegionIds(m1L5, region, side)).ToList(), 2, 4, 8);
                Connect("cb-out->aras:" + side, Ids(cbOut[s]), Ids(aras[s]), 2, 4, 8);

                // Basal ganglia Go/NoGo: select among competing programs.
                // Go (D1) facilitates a program, NoGo (D2) suppresses it.
                // Inputs: PFC goals, ARAS (arousal), insula (interoception).
                // Output: program pyramidal cells (modulates selection) and
                // ARAS. This is action selection, not a scripted sequence.
                var goals = Goals.SelectMany(goal => PfcPy(goal, s)).ToList();
                Connect("goals->bg-go:" + side, goals, Ids(bgGo[s]), 6, 8, 14);
                Connect("goals->bg-nogo:" + side, goals, Ids(bgNoGo[s]), 6, 8, 14);
                Connect("aras->bg-go:" + side, Ids(aras[s]), Ids(bgGo[s]), 4, 6, 12);
                Connect("aras->bg-nogo:" + side, Ids(aras[s]), Ids(bgNoGo[s]), 4, 6, 12);
                Connect("insula->bg-go:" + side, Ids(insulaL23[s]), Ids(bgGo[s]), 4, 6, 12);
                Connect("insula->bg-nogo:" + side, Ids(insulaL23[s]), Ids(bgNoGo[s]), 4, 6, 12);
                Connect("bg-go->bg-out:" + side, Ids(bgGo[s]), Ids(bgOut[s]), 6, 8, 14);
                Connect("bg-nogo->bg-out:" + side, Ids(bgNoGo[s]), Ids(bgOut[s]), 6, 8, 14);
                Connect("bg-out->pm:" + side, Ids(bgOut[s]), Programs.SelectMany(program => PmPy(program, s)).ToList(), 4, 6, 12);
                Connect("bg-out->aras:" + side, Ids(bgOut[s]), Ids(aras[s]), 4, 6, 12);

                // Dopamine system (VTA/SNc): reward prediction error. The
                // VTA receives amygdala (threat/reward), insula (interoception)
                // and ARAS (arousal) and computes a phasic dopamine signal.
                // SNc provides a tonic baseline. The output projects to the
                // basal ganglia (Go/NoGo learning), PFC (goal valuation) and
                // amygdala (valence). This is the three-factor teaching signal
                // the in-game plasticity consumes.
                Connect("amygdala->da-vta:" + side, Ids(amLa[s]), Ids(daVta[s]), 6, 8, 14);
                Connect("insula->da-vta:" + side, Ids(insulaL23[s]), Ids(daVta[s]), 4, 6, 12);
                Connect("aras->da-vta:" + side, Ids(aras[s]), Ids(daVta[s]), 4, 6, 12);
                Connect("hypothalamus->da-vta:" + side, Ids(hypAir[s]), Ids(daVta[s]), 4, 6, 12);
                Connect("da-vta->da-sn:" + side, Ids(daVta[s]), Ids(daSn[s]), 4, 6, 12);
                Connect("da-sn->da-out:" + side, Ids(daSn[s]), Ids(daOut[s]), 6, 8, 14);
                Connect("da-vta->da-out:" + side, Ids(daVta[s]), Ids(daOut[s]), 6, 8, 14);
                Connect("da-out->bg-go:" + side, Ids(daOut[s]), Ids(bgGo[s]), 4, 6, 12);
                Connect("da-out->bg-nogo:" + side, Ids(daOut[s]), Ids(bgNoGo[s]), 4, 6, 12);
                Connect("da-out->pfc:" + side, Ids(daOut[s]), Goals.SelectMany(goal => PfcPy(goal, s)).ToList(), 4, 6, 12);
                Connect("da-out->amygdala:" + side, Ids(daOut[s]), Ids(amLa[s]), 4, 6, 12);
                Connect("da-out->aras:" + side, Ids(daOut[s]), Ids(aras[s]), 4, 6, 12);
            }

            // Corpus callosum: inter-hemispheric commissural fibers connecting
            // homologous association and motor areas. Excitatory, moderate
            // weight, so activity on one side recruits the other (bilateral
            // coordination and hemispheric transfer). These are long-range
            // edges appended after all intra-hemispheric wiring; no new
            // neurons are added.
            Connect("callosum-v1:" + "L->R", Ids(v1L23[0]), Ids(v1L23[1]), 4, 8, 14);
            Connect("callosum-v1:" + "R->L", Ids(v1L23[1]), Ids(v1L23[0]), 4, 8, 14);
            Connect("callosum-a1:" + "L->R", Ids(a1L23[0]), Ids(a1L23[1]), 4, 8, 14);
            Connect("callosum-a1:" + "R->L", Ids(a1L23[1]), Ids(a1L23[0]), 4, 8, 14);
            Connect("callosum-sma:" + "L->R", Ids(smaOut[0]), Ids(smaOut[1]), 4, 8, 14);
            Connect("callosum-sma:" + "R->L", Ids(smaOut[1]), Ids(smaOut[0]), 4, 8, 14);
            Connect("callosum-insula:" + "L->R", Ids(insulaL23[0]), Ids(insulaL23[1]), 4, 8, 14);
            Connect("callosum-insula:" + "R->L", Ids(insulaL23[1]), Ids(insulaL23[0]), 4, 8, 14);
            foreach (var goal in Goals)
            {
                Connect("callosum-pfc-" + goal + ":L->R", PfcPy(goal, 0), PfcPy(goal, 1), 2, 6, 12);
                Connect("callosum-pfc-" + goal + ":R->L", PfcPy(goal, 1), PfcPy(goal, 0), 2, 6, 12);
            }
            Connect("callosum-ppc:L->R", Ids(ppcPy[0]), Ids(ppcPy[1]), 4, 8, 14);
            Connect("callosum-ppc:R->L", Ids(ppcPy[1]), Ids(ppcPy[0]), 4, 8, 14);
            Connect("callosum-aras:L->R", Ids(aras[0]), Ids(aras[1]), 4, 6, 12);
            Connect("callosum-aras:R->L", Ids(aras[1]), Ids(aras[0]), 4, 6, 12);

            if (build.Edges.Count < 30000)
            {
                throw new InvalidOperationException("The augmented graph is unexpectedly sparse: " + build.Edges.Count + " edges.");
            }

            // Group edges by presynaptic new neuron. The writer appends the
            // resulting rows after the untouched base rows.
            build.Edges.Sort((left, right) => left.Pre != right.Pre ? left.Pre.CompareTo(right.Pre) : left.Post.CompareTo(right.Post));
            return build;
        }

        private static FlybData ReadFlyb(BinaryReader reader)
        {
            if (reader.ReadByte() != (byte)'F' || reader.ReadByte() != (byte)'L' ||
                reader.ReadByte() != (byte)'Y' || reader.ReadByte() != (byte)'B')
            {
                throw new InvalidDataException("Not a FLYB payload.");
            }

            var version = reader.ReadUInt32();
            if (version != 1) throw new InvalidDataException("Unsupported FLYB version " + version);
            var neuronCount = checked((int)reader.ReadUInt32());
            var edgeCount = checked((int)reader.ReadUInt32());
            var retinaCount = checked((int)reader.ReadUInt32());
            var dataset = ReadString16(reader);
            var description = ReadString32(reader);
            var tables = new string[10][];
            for (var i = 0; i < tables.Length; i++) tables[i] = ReadTable(reader);

            var ids = new long[neuronCount];
            for (var i = 0; i < ids.Length; i++) ids[i] = reader.ReadInt64();
            var types = ReadInt32Array(reader, neuronCount);
            var superclasses = reader.ReadBytes(neuronCount);
            var classes = reader.ReadBytes(neuronCount);
            var subclasses = ReadUInt16Array(reader, neuronCount);
            var unknown1 = reader.ReadBytes(neuronCount);
            var signs = ReadSByteArray(reader, neuronCount);
            var sides = reader.ReadBytes(neuronCount);
            var unknown2 = ReadSByteArray(reader, neuronCount);
            var unknown3 = ReadSByteArray(reader, neuronCount);
            var unknown4 = reader.ReadBytes(neuronCount);
            var unknown5 = reader.ReadBytes(neuronCount);
            var unknown6 = reader.ReadBytes(neuronCount);
            var nerves = reader.ReadBytes(neuronCount);
            var soma = new float[checked(neuronCount * 3)];
            for (var i = 0; i < soma.Length; i++) soma[i] = reader.ReadSingle();
            var unknown7 = ReadInt32Array(reader, neuronCount);
            var unknown8 = ReadInt32Array(reader, neuronCount);
            var rows = ReadInt32Array(reader, neuronCount + 1);
            var posts = ReadInt32Array(reader, edgeCount);
            var weights = ReadUInt16Array(reader, edgeCount);
            var retina = reader.ReadBytes(checked(retinaCount * 8));
            if (rows.Length == 0 || rows[0] != 0 || rows[^1] != edgeCount)
            {
                throw new InvalidDataException("Invalid CSR rows.");
            }

            return new FlybData
            {
                NeuronCount = neuronCount,
                EdgeCount = edgeCount,
                RetinaCount = retinaCount,
                Dataset = dataset,
                Description = description,
                Tables = tables,
                Ids = ids,
                Types = types,
                Superclasses = superclasses,
                Classes = classes,
                Subclasses = subclasses,
                Unknown1 = unknown1,
                Signs = signs,
                Sides = sides,
                Unknown2 = unknown2,
                Unknown3 = unknown3,
                Unknown4 = unknown4,
                Unknown5 = unknown5,
                Unknown6 = unknown6,
                Nerves = nerves,
                Soma = soma,
                Unknown7 = unknown7,
                Unknown8 = unknown8,
                Rows = rows,
                Posts = posts,
                Weights = weights,
                Retina = retina
            };
        }

        private static byte[] WriteFlyb(FlybData source, BuildResult build, string dataset)
        {
            var newCount = source.NeuronCount + build.Neurons.Count;
            var newEdgeCount = source.EdgeCount + build.Edges.Count;
            var tables = source.Tables.Select(table => table.ToList()).ToList();

            var typeIndexes = new int[build.Neurons.Count];
            var superclassIndexes = new byte[build.Neurons.Count];
            var classIndexes = new byte[build.Neurons.Count];
            var subclassIndexes = new ushort[build.Neurons.Count];
            var sideIndexes = new byte[build.Neurons.Count];
            var nerveIndexes = new byte[build.Neurons.Count];
            var soma = new float[checked(build.Neurons.Count * 3)];
            for (var i = 0; i < build.Neurons.Count; i++)
            {
                var neuron = build.Neurons[i];
                typeIndexes[i] = Intern(tables[0], neuron.Type);
                superclassIndexes[i] = checked((byte)Intern(tables[1], neuron.Superclass));
                classIndexes[i] = checked((byte)Intern(tables[2], neuron.Class));
                subclassIndexes[i] = checked((ushort)Intern(tables[3], neuron.Subclass));
                sideIndexes[i] = checked((byte)Intern(tables[5], neuron.Side));
                nerveIndexes[i] = 0;
                soma[i * 3] = neuron.X;
                soma[i * 3 + 1] = neuron.Y;
                soma[i * 3 + 2] = neuron.Z;
            }

            var rows = new int[newCount + 1];
            Array.Copy(source.Rows, rows, source.Rows.Length);
            var cursor = source.EdgeCount;
            var edgeIndex = 0;
            for (var i = 0; i < build.Neurons.Count; i++)
            {
                rows[source.NeuronCount + i] = cursor;
                while (edgeIndex < build.Edges.Count && build.Edges[edgeIndex].Pre == source.NeuronCount + i)
                {
                    cursor++;
                    edgeIndex++;
                }
            }

            rows[newCount] = cursor;
            if (cursor != newEdgeCount) throw new InvalidOperationException("Edge accounting mismatch: cursor=" + cursor + " expected=" + newEdgeCount + " added=" + build.Edges.Count + " consumed=" + edgeIndex);

            var description = JsonSerializer.Serialize(new
            {
                dataset,
                base_dataset = source.Dataset,
                augmentation = "human-motor:v1+sensorimotor:v1+cortex:v1",
                augmentation_note = "Synthetic bilateral human motor-control, sensorimotor-core and cortical populations appended deterministically; not a human connectome recording.",
                neurons = newCount,
                edges = newEdgeCount,
                added_neurons = build.Neurons.Count,
                added_edges = build.Edges.Count,
                min_weight = 5,
                retina_entries = source.RetinaCount,
                nt_signs = new { acetylcholine = 1, glutamate = -1, gaba = -1, histamine = -1, dopamine = 1, octopamine = 1, serotonin = 1, unclear = 1, empty = 1 }
            }, JsonOptions);

            using var memory = new MemoryStream();
            using (var writer = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(Encoding.ASCII.GetBytes("FLYB"));
                writer.Write(1u);
                writer.Write(checked((uint)newCount));
                writer.Write(checked((uint)newEdgeCount));
                writer.Write(checked((uint)source.RetinaCount));
                WriteString16(writer, dataset);
                WriteString32(writer, description);
                foreach (var table in tables)
                {
                    if (table.Count > ushort.MaxValue) throw new InvalidDataException("String table is too large.");
                    writer.Write(checked((ushort)table.Count));
                    foreach (var value in table) WriteString16(writer, value);
                }

                for (var i = 0; i < source.NeuronCount; i++) writer.Write(source.Ids[i]);
                for (var i = 0; i < build.Neurons.Count; i++) writer.Write(10_000_000_000L + i);
                for (var i = 0; i < source.NeuronCount; i++) writer.Write(source.Types[i]);
                for (var i = 0; i < typeIndexes.Length; i++) writer.Write(typeIndexes[i]);
                writer.Write(source.Superclasses);
                writer.Write(superclassIndexes);
                writer.Write(source.Classes);
                writer.Write(classIndexes);
                for (var i = 0; i < source.NeuronCount; i++) writer.Write(source.Subclasses[i]);
                for (var i = 0; i < subclassIndexes.Length; i++) writer.Write(subclassIndexes[i]);
                writer.Write(source.Unknown1);
                writer.Write(new byte[build.Neurons.Count]);
                for (var i = 0; i < source.NeuronCount; i++) writer.Write(source.Signs[i]);
                for (var i = 0; i < build.Neurons.Count; i++) writer.Write(build.Neurons[i].Sign);
                writer.Write(source.Sides);
                writer.Write(sideIndexes);
                for (var i = 0; i < source.NeuronCount; i++) writer.Write(source.Unknown2[i]);
                for (var i = 0; i < build.Neurons.Count; i++) writer.Write((sbyte)0);
                for (var i = 0; i < source.NeuronCount; i++) writer.Write(source.Unknown3[i]);
                for (var i = 0; i < build.Neurons.Count; i++) writer.Write((sbyte)0);
                writer.Write(source.Unknown4);
                writer.Write(new byte[build.Neurons.Count]);
                writer.Write(source.Unknown5);
                writer.Write(new byte[build.Neurons.Count]);
                writer.Write(source.Unknown6);
                writer.Write(new byte[build.Neurons.Count]);
                writer.Write(source.Nerves);
                writer.Write(nerveIndexes);
                for (var i = 0; i < source.Soma.Length; i++) writer.Write(source.Soma[i]);
                for (var i = 0; i < soma.Length; i++) writer.Write(soma[i]);
                for (var i = 0; i < source.NeuronCount; i++) writer.Write(source.Unknown7[i]);
                for (var i = 0; i < build.Neurons.Count; i++) writer.Write(0);
                for (var i = 0; i < source.NeuronCount; i++) writer.Write(source.Unknown8[i]);
                for (var i = 0; i < build.Neurons.Count; i++) writer.Write(0);
                for (var i = 0; i < rows.Length; i++) writer.Write(rows[i]);
                for (var i = 0; i < source.EdgeCount; i++) writer.Write(source.Posts[i]);
                foreach (var edge in build.Edges) writer.Write(edge.Post);
                for (var i = 0; i < source.EdgeCount; i++) writer.Write(source.Weights[i]);
                foreach (var edge in build.Edges) writer.Write(checked((ushort)edge.Weight));
                writer.Write(source.Retina);
            }

            return memory.ToArray();
        }

        private static byte[] Compress(byte[] raw)
        {
            using var memory = new MemoryStream();
            using (var gzip = new GZipStream(memory, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                gzip.Write(raw, 0, raw.Length);
            }

            return memory.ToArray();
        }

        private static int Intern(List<string> table, string value)
        {
            var index = table.IndexOf(value);
            if (index >= 0) return index;
            if (table.Count >= 65535) throw new InvalidDataException("String table overflow.");
            table.Add(value);
            return table.Count - 1;
        }

        private static string ReadString16(BinaryReader reader)
        {
            var length = reader.ReadUInt16();
            return Encoding.UTF8.GetString(reader.ReadBytes(length));
        }

        private static string ReadString32(BinaryReader reader)
        {
            var length = reader.ReadUInt32();
            if (length > 8388608) throw new InvalidDataException("String32 is too large.");
            return Encoding.UTF8.GetString(reader.ReadBytes(checked((int)length)));
        }

        private static string[] ReadTable(BinaryReader reader)
        {
            var count = reader.ReadUInt16();
            var values = new string[count];
            for (var i = 0; i < count; i++) values[i] = ReadString16(reader);
            if (values.Length == 0 || values[0] != "") throw new InvalidDataException("Invalid string table.");
            return values;
        }

        private static int[] ReadInt32Array(BinaryReader reader, int count)
        {
            var values = new int[count];
            for (var i = 0; i < count; i++) values[i] = reader.ReadInt32();
            return values;
        }

        private static ushort[] ReadUInt16Array(BinaryReader reader, int count)
        {
            var values = new ushort[count];
            for (var i = 0; i < count; i++) values[i] = reader.ReadUInt16();
            return values;
        }

        private static sbyte[] ReadSByteArray(BinaryReader reader, int count)
        {
            var values = new sbyte[count];
            for (var i = 0; i < count; i++) values[i] = reader.ReadSByte();
            return values;
        }

        private static void WriteString16(BinaryWriter writer, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length > ushort.MaxValue) throw new InvalidDataException("String16 is too large.");
            writer.Write(checked((ushort)bytes.Length));
            writer.Write(bytes);
        }

        private static void WriteString32(BinaryWriter writer, string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            writer.Write(checked((uint)bytes.Length));
            writer.Write(bytes);
        }

        private static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

        // Offline training bake (tools/Train). The tool only marks the bake as
        // kept when its held-out scenarios improved over the untrained payload;
        // a stale or rejected bake is ignored so the deterministic graph stays
        // exactly reproducible.
        private static TrainedWeightsFile? TryLoadTrainedWeights(string root, out string status)
        {
            status = "not present";
            var path = Path.Combine(root, "assets", "connectome", "trained-weights.json");
            if (!File.Exists(path)) return null;
            try
            {
                var trained = JsonSerializer.Deserialize<TrainedWeightsFile>(File.ReadAllText(path));
                if (trained == null) { status = "unreadable"; return null; }
                if (!trained.Kept) { status = "rejected by the holdout gate (kept=false)"; return null; }
                if (trained.Dataset != DatasetIdentity)
                {
                    status = "rejected: dataset mismatch (" + trained.Dataset + " != " + DatasetIdentity + ")";
                    return null;
                }
                status = "kept, " + trained.Edges.Count + " edges";
                return trained;
            }
            catch (Exception exception)
            {
                status = "rejected: " + exception.GetType().Name + " - " + exception.Message;
                return null;
            }
        }

        private sealed class TrainedWeightsFile
        {
            public string Dataset { get; set; } = "";
            public int EdgeStart { get; set; }
            public string SourceSha256 { get; set; } = "";
            public bool Kept { get; set; }
            public List<TrainedEdgeFile> Edges { get; set; } = [];
        }

        private sealed class TrainedEdgeFile
        {
            public int Index { get; set; }
            public int RawWeight { get; set; }
        }

        private static ulong StableSeed(string value)
        {
            ulong hash = 14695981039346656037UL;
            foreach (var character in value)
            {
                hash ^= character;
                hash *= 1099511628211UL;
            }

            return hash == 0 ? 0x9E3779B97F4A7C15UL : hash;
        }

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        };

        private sealed class FlybData
        {
            public int NeuronCount, EdgeCount, RetinaCount;
            public string Dataset = "", Description = "";
            public string[][] Tables = [];
            public long[] Ids = [];
            public int[] Types = [];
            public byte[] Superclasses = [], Classes = [], Unknown1 = [], Sides = [];
            public ushort[] Subclasses = [];
            public sbyte[] Signs = [], Unknown2 = [], Unknown3 = [];
            public byte[] Unknown4 = [], Unknown5 = [], Unknown6 = [], Nerves = [];
            public float[] Soma = [];
            public int[] Unknown7 = [], Unknown8 = [], Rows = [], Posts = [];
            public ushort[] Weights = [];
            public byte[] Retina = [];
        }

        private sealed class NeuronSpec
        {
            public string Type = "", Superclass = "", Class = "", Subclass = "", Side = "";
            public sbyte Sign;
            public float X, Y, Z;
        }

        private readonly struct Edge(int pre, int post, int weight)
        {
            public readonly int Pre = pre, Post = post, Weight = weight;
        }

        private sealed class Group(string type, int start, int count, string side, string? region,
            string superclass, string neuronClass, string subclass, sbyte sign)
        {
            public readonly string Type = type;
            public readonly int Start = start, Count = count;
            public readonly string Side = side;
            public readonly string? Region = region;
            public readonly string Superclass = superclass, Class = neuronClass, Subclass = subclass;
            public readonly sbyte Sign = sign;
            public IEnumerable<int> Ids
            {
                get
                {
                    for (var i = 0; i < Count; i++) yield return Start + i;
                }
            }
        }

        private sealed class BuildResult
        {
            public readonly List<NeuronSpec> Neurons = [];
            public readonly List<Edge> Edges = [];
            public readonly List<Group> Groups = [];
            public readonly SortedDictionary<string, int> RuleCounts = new(StringComparer.Ordinal);
        }

        private struct Rng(ulong seed)
        {
            private ulong state = seed;

            public ulong Next()
            {
                var value = state;
                value ^= value << 13;
                value ^= value >> 7;
                value ^= value << 17;
                state = value;
                return value;
            }
        }

        private sealed class AugmentationManifest
        {
            public string Source { get; set; } = "";
            public string Output { get; set; } = "";
            public string Dataset { get; set; } = "";
            public string SourceSha256 { get; set; } = "";
            public int SourceBytes { get; set; }
            public string OutputSha256 { get; set; } = "";
            public int OutputBytes { get; set; }
            public int RawBytes { get; set; }
            public int NeuronCount { get; set; }
            public int EdgeCount { get; set; }
            public int RetinaCount { get; set; }
            public int AddedNeurons { get; set; }
            public int AddedEdges { get; set; }
            public int TrainedEdges { get; set; }
            public string Seed { get; set; } = "";
            public List<GroupManifest> Groups { get; set; } = [];
            public List<RuleManifest> Rules { get; set; } = [];
        }

        private sealed class GroupManifest
        {
            public string Type { get; set; } = "";
            public int Count { get; set; }
            public string Side { get; set; } = "";
            public string? Region { get; set; }
            public string Superclass { get; set; } = "";
            public string Class { get; set; } = "";
            public string Subclass { get; set; } = "";
            public int Sign { get; set; }

            public static GroupManifest From(Group group) => new()
            {
                Type = group.Type,
                Count = group.Count,
                Side = group.Side,
                Region = group.Region,
                Superclass = group.Superclass,
                Class = group.Class,
                Subclass = group.Subclass,
                Sign = group.Sign
            };
        }

        private sealed class RuleManifest
        {
            public string Rule { get; set; } = "";
            public int Edges { get; set; }
        }
    }
}
