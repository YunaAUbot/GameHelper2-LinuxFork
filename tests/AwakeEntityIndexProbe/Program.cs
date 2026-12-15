using GameHelper.RemoteEnums.Entity;
using GameHelper.RemoteObjects.States.InGameStateObjects;
using GameOffsets.Objects.States.InGameState;

var index = new AwakeEntityIndex();
var item = new Entity(EntityTypes.Item, EntitySubtypes.None);
var chest = new Entity(EntityTypes.Chest, EntitySubtypes.SuppliesChest);
var player = new Entity(EntityTypes.Player, EntitySubtypes.PlayerOther);
var entries = new Dictionary<EntityNodeKey, Entity> { [new(1)] = item, [new(2)] = chest, [new(3)] = player };
var enumerations = 0;
Expect(index.Get(EntityTypes.Item, Read()), item);
Expect(index.Get(EntitySubtypes.SuppliesChest, Read()), chest);
Expect(index.Get(EntitySubtypes.PlayerOther, Read()), player);
Expect(index.Get(EntitySubtypes.SuppliesChest, Read()), chest);
if (enumerations != 3) throw new Exception("Repeated queries reread the source.");

chest.EntitySubtype = EntitySubtypes.None;
entries.Remove(new(1));
var newItem = new Entity(EntityTypes.Item, EntitySubtypes.None);
entries[new(4)] = newItem;
index.Invalidate();
Expect(index.Get(EntitySubtypes.SuppliesChest, Read()));
Expect(index.Get(EntityTypes.Item, Read()), newItem);
Expect(index.Get(EntitySubtypes.PlayerOther, Read()), player);
if (enumerations != 4) throw new Exception("Warm categories were not updated in one pass.");

entries.Clear();
index.Clear();
Expect(index.Get(EntitySubtypes.PlayerOther, Read()));
Console.WriteLine("PASS: entity categories share a frame snapshot and invalidate on changes and area reset.");

IEnumerable<KeyValuePair<EntityNodeKey, Entity>> Read()
{
    enumerations++;
    foreach (var entry in entries) yield return entry;
}

static void Expect(IReadOnlyList<Entity> actual, params Entity[] expected)
{
    if (!actual.SequenceEqual(expected)) throw new Exception("Unexpected entity category contents.");
}

namespace GameOffsets.Objects.States.InGameState
{
    internal readonly record struct EntityNodeKey(int Id);
}

namespace GameHelper.RemoteObjects.States.InGameStateObjects
{
    internal sealed class Entity(EntityTypes type, EntitySubtypes subtype)
    {
        internal EntityTypes EntityType { get; set; } = type;
        internal EntitySubtypes EntitySubtype { get; set; } = subtype;
    }
}
