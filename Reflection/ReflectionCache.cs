using System;
using System.Collections.Generic;
using System.Reflection;

namespace SkadiNet
{
    internal static partial class ReflectionCache
    {
        internal static readonly Guid VerifiedClientValheimMvid = new Guid("e4cfc702-61ab-46d1-9f39-cc2deb9bc839");
        internal static readonly Guid VerifiedDedicatedValheimMvid = new Guid("c366779d-f99d-449d-a9e1-6b4e0a4d1800");

        private static readonly Dictionary<Type, Dictionary<string, FieldInfo>> FieldCache = new Dictionary<Type, Dictionary<string, FieldInfo>>();
        private static readonly Dictionary<Type, KeyValueEntryAccessors> KeyValueAccessorsByType = new Dictionary<Type, KeyValueEntryAccessors>();

        internal static void Initialize()
        {
            FieldCache.Clear();
            KeyValueAccessorsByType.Clear();

            InitializeNetReflection();
            InitializeZdoReflection();
            InitializeGameplayReflection();
            NetReflection.Initialize();
            ZdoReflection.Initialize();
            ZPackageTools.Initialize();
        }

        internal static FieldInfo SilentField(Type type, string name)
        {
            if (type == null || string.IsNullOrEmpty(name)) return null;

            const BindingFlags flags =
                BindingFlags.Instance |
                BindingFlags.Static |
                BindingFlags.Public |
                BindingFlags.NonPublic |
                BindingFlags.DeclaredOnly;

            for (Type current = type; current != null; current = current.BaseType)
            {
                FieldInfo field = current.GetField(name, flags);
                if (field != null) return field;
            }

            return null;
        }

    }
}
