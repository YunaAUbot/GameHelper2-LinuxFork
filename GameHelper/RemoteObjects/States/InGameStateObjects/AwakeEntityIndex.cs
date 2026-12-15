namespace GameHelper.RemoteObjects.States.InGameStateObjects;

using System.Collections.Generic;
using GameHelper.RemoteEnums.Entity;
using GameOffsets.Objects.States.InGameState;

// Lists are borrowed until the next entity update. Only queried categories have a list.
internal sealed class AwakeEntityIndex
{
    private sealed class Bucket
    {
        internal readonly List<Entity> Items = new();
        internal bool Used;
    }

    private readonly Dictionary<EntityTypes, Bucket> types = new();
    private readonly Dictionary<EntitySubtypes, Bucket> subtypes = new();
    private bool pending;

    internal void Invalidate() => this.pending = true;

    internal void Clear()
    {
        this.types.Clear();
        this.subtypes.Clear();
        this.pending = true;
    }

    internal IReadOnlyList<Entity> Get(EntityTypes type, IEnumerable<KeyValuePair<EntityNodeKey, Entity>> source)
    {
        this.Refresh(source);
        if (!this.types.TryGetValue(type, out var bucket))
        {
            this.types.Add(type, bucket = new());
            foreach (var pair in source)
                if (pair.Value.EntityType == type) bucket.Items.Add(pair.Value);
        }
        bucket.Used = true;
        return bucket.Items;
    }

    internal IReadOnlyList<Entity> Get(EntitySubtypes subtype, IEnumerable<KeyValuePair<EntityNodeKey, Entity>> source)
    {
        this.Refresh(source);
        if (!this.subtypes.TryGetValue(subtype, out var bucket))
        {
            this.subtypes.Add(subtype, bucket = new());
            foreach (var pair in source)
                if (pair.Value.EntitySubtype == subtype) bucket.Items.Add(pair.Value);
        }
        bucket.Used = true;
        return bucket.Items;
    }

    private void Refresh(IEnumerable<KeyValuePair<EntityNodeKey, Entity>> source)
    {
        if (!this.pending) return;
        this.pending = false;
        RemoveUnused(this.types);
        RemoveUnused(this.subtypes);
        if (this.types.Count == 0 && this.subtypes.Count == 0) return;

        foreach (var pair in source)
        {
            var entity = pair.Value;
            if (this.types.TryGetValue(entity.EntityType, out var type)) type.Items.Add(entity);
            if (this.subtypes.TryGetValue(entity.EntitySubtype, out var subtype)) subtype.Items.Add(entity);
        }
    }

    private static void RemoveUnused<TKey>(Dictionary<TKey, Bucket> buckets) where TKey : notnull
    {
        // Dictionary.Remove does not invalidate its enumerators on .NET Core 3.0+.
        foreach (var (key, bucket) in buckets)
        {
            if (!bucket.Used)
                buckets.Remove(key);
            else
            {
                bucket.Items.Clear();
                bucket.Used = false;
            }
        }
    }
}
