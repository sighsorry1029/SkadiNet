using System;
using System.IO;
using System.Reflection;
using HarmonyLib;

namespace SkadiNet
{
    [HarmonyPatch]
    internal static class PackageWritePatch
    {
        private static Func<object, object> _stream;
        private static Func<object, object> _writer;

        private static MethodBase TargetMethod()
        {
            Type package = ReflectionCache.ZPackageType;
            return package == null ? null : AccessTools.DeclaredMethod(package, "Write", new[] { package });
        }

        private static bool Prepare()
        {
            Type package = ReflectionCache.ZPackageType;
            FieldInfo stream = AccessTools.Field(package, "m_stream");
            FieldInfo writer = AccessTools.Field(package, "m_writer");
            var target = TargetMethod();
            var snapshot = package?.GetMethod("GetArray", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
                null, Type.EmptyTypes, null);
            if (target == null || snapshot == null || stream?.FieldType != typeof(MemoryStream) || writer?.FieldType != typeof(BinaryWriter))
                return false;
            // Only replace the verified snapshot copy. Newer games flush then write directly
            // from GetBuffer(), including their own exception and destination-mutation order.
            try
            {
                if (CandidateCacheContract.Fingerprint(target) != "F340034D85967E07A53E810724687A467A4E48999BEA97896BFCF2BD943332B5" ||
                    CandidateCacheContract.Fingerprint(snapshot) != "4FA2B3A68E4DA550EEC94C68091D9D36C1E189C2DBF40A708858DB4FC1E158DA")
                    return false;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning("Skipped nested package write optimization: " + ex.Message);
                return false;
            }
            _stream = ReflectionDelegateFactory.BoxedFieldGetter(stream);
            _writer = ReflectionDelegateFactory.BoxedFieldGetter(writer);
            return _stream != null && _writer != null;
        }

        private static bool Prefix(object __instance, object __0, bool __runOriginal)
        {
            if (!__runOriginal || ModConfig.Enabled?.Value != true)
                return true;
            return !TryWrite(__instance, __0);
        }

        internal static bool TryWrite(object destination, object source)
        {
            if (source == null || destination == null || ReferenceEquals(source, destination)) return false;
            var sourceStream = _stream(source) as MemoryStream;
            var destinationStream = _stream(destination) as MemoryStream;
            var sourceWriter = _writer(source) as BinaryWriter;
            var destinationWriter = _writer(destination) as BinaryWriter;
            if (sourceStream?.GetType() != typeof(MemoryStream) || destinationStream?.GetType() != typeof(MemoryStream) ||
                sourceWriter?.GetType() != typeof(BinaryWriter) || destinationWriter?.GetType() != typeof(BinaryWriter) ||
                !ReferenceEquals(sourceWriter.BaseStream, sourceStream) || !ReferenceEquals(destinationWriter.BaseStream, destinationStream) ||
                ReferenceEquals(sourceStream, destinationStream)) return false;

            // GetArray flushes both before taking a snapshot. Keep that ordering.
            sourceWriter.Flush();
            sourceStream.Flush();
            if (!sourceStream.TryGetBuffer(out ArraySegment<byte> sourceBytes) ||
                !destinationStream.TryGetBuffer(out ArraySegment<byte> destinationBytes) ||
                ReferenceEquals(sourceBytes.Array, destinationBytes.Array)) return false;

            // All fallbacks precede mutation. Errors after writing begins propagate.
            destinationWriter.Write(sourceBytes.Count);
            destinationWriter.Write(sourceBytes.Array, sourceBytes.Offset, sourceBytes.Count);
            return true;
        }
    }
}
