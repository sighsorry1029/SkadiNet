using System;
using System.Collections.Generic;
using System.Reflection;

namespace SkadiNet
{
    internal static partial class ReflectionCache
    {
        private static readonly Dictionary<Type, Dictionary<string, FieldInfo>> FieldCache = new Dictionary<Type, Dictionary<string, FieldInfo>>();
        private static readonly Dictionary<Type, PropertyInfo> KeyPropertiesByType = new Dictionary<Type, PropertyInfo>();

        internal static void Initialize()
        {
            FieldCache.Clear();
            KeyPropertiesByType.Clear();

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
