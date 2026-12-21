using System;

namespace Magicweave
{
    // Core has noEngineReferences, so it cannot see UnityEngine.Scripting.PreserveAttribute.
    // UnityLinker honours any attribute named PreserveAttribute, whatever its namespace.
    [AttributeUsage(AttributeTargets.All)]
    internal sealed class PreserveAttribute : Attribute
    {
    }
}
