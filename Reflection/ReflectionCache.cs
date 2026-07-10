using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace SkadiNet
{
    internal static partial class ReflectionCache
    {
        private static readonly Dictionary<Type, Dictionary<string, FieldInfo>> FieldCache = new Dictionary<Type, Dictionary<string, FieldInfo>>();
        private static readonly Dictionary<Type, KeyValueEntryAccessors> KeyValueAccessorsByType = new Dictionary<Type, KeyValueEntryAccessors>();

        internal static void Initialize()
        {
            FieldCache.Clear();
            KeyValueAccessorsByType.Clear();

            InitializeNetReflection();
            InitializeZdoReflection();
            InitializeRpcReflection();
            InitializeGameplayReflection();
            NetReflection.Initialize();
            ZdoReflection.Initialize();
            RpcReflection.Initialize();
            ZPackageTools.Initialize();
            LogCapabilitySummary();
        }

        private static FieldInfo FieldByQualifiedName(string typeAndField)
        {
            if (string.IsNullOrEmpty(typeAndField)) return null;
            int split = typeAndField.LastIndexOf(':');
            if (split <= 0 || split >= typeAndField.Length - 1) return null;

            Type type = AccessTools.TypeByName(typeAndField.Substring(0, split));
            return SilentField(type, typeAndField.Substring(split + 1));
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
