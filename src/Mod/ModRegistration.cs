using UnityEngine;
using Mod;

// The loader entry point intentionally uses the author's unique namespace.
// changing that project-wide would alter every game-facing type name.
#pragma warning disable IDE0130
namespace ShadowNineX.PersonConnectome
{
    public static class ModEntry
    {
        public static void Main()
        {
            var human = ModAPI.FindSpawnable("Human");
            if (human == null)
            {
                Debug.Log("Person Connectome: Human spawnable was not found; active variation was not registered.");
                return;
            }

            ModAPI.Register(new SpawnableModification
            {
                OriginalItem = human,
                NameOverride = "Human — Brain Linked",
                DescriptionOverride = "Looks like a stock Human. A real connectome (182,562 neurons, 6,413,690 synapses, including appended synthetic human-motor, sensorimotor, cortical, water, interoceptive and commissural circuits) runs its nervous system: it sees, moves, swims, feels pain, keeps its balance and learns from what happens to it. Learning is always on. Press F6 for the brain panel.",
                CategoryOverride = ModAPI.FindCategory("Entities"),
                AfterSpawn = instance =>
                {
                    if (instance != null && instance.GetComponent<PersonConnectomeController>() == null)
                    {
                        instance.AddComponent<PersonConnectomeController>();
                    }
                }
            });
        }
    }

}
#pragma warning restore IDE0130
