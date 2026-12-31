using System;
using System.Reflection;
using Robust.Shared.EntitySerialization;
using Robust.Shared.GameObjects;

namespace Content.Server.SS220.RoundSnapshots;

internal static class RoundSnapshotEngine
{
    // RobustToolbox is a separate upstream repository. Negotiate the optional
    // snapshot-only API without requiring a modified submodule to compile content.
    private static readonly FieldInfo? ActorInclusionField = GetActorInclusionField();

    internal static bool Available => ActorInclusionField != null;

    private static FieldInfo? GetActorInclusionField()
    {
        var field = typeof(SerializationOptions).GetField(
            "IncludeNonMapSavableInSave", BindingFlags.Public | BindingFlags.Instance);
        return field?.FieldType == typeof(Func<EntityUid, bool>) && !field.IsInitOnly ? field : null;
    }

    internal static bool TryCreateOptions(Func<EntityUid, bool> includeActor, out SerializationOptions options)
    {
        options = SerializationOptions.Default with
        {
            Category = FileCategory.Save,
            MissingEntityBehaviour = MissingEntityBehaviour.Error,
        };

        if (ActorInclusionField == null)
            return false;

        // The native options are a value type; unbox after setting the optional field.
        object boxed = options;
        ActorInclusionField.SetValue(boxed, includeActor);
        options = (SerializationOptions) boxed;
        return true;
    }
}
