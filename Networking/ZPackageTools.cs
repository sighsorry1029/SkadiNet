using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using HarmonyLib;

namespace SkadiNet
{
    internal static class ZPackageTools
    {
        internal const int CompressionMagic = 0x434E4B53; // "SKNC" little-endian
        internal const int CompressionProtocol = 1;
        internal const int CompressionAlgoDeflate = 1;
        private const int MaxDecompressedPackageBytes = 64 * 1024 * 1024;
        private const int InflateBufferBytes = 81920;

        private static ConstructorInfo _ctorEmpty;
        private static ConstructorInfo _ctorBytes;
        private static MethodInfo _writeInt;
        private static MethodInfo _writeString;
        private static MethodInfo _writeByteArray;
        private static MethodInfo _readInt;
        private static MethodInfo _readByteArray;
        private static MethodInfo _readString;
        private static MethodInfo _getArray;
        private static MethodInfo _size;
        private static MethodInfo _setPos;
        private static MethodInfo _getPos;
        private static MethodInfo _loadBytes;

        internal static void Initialize()
        {
            Type t = ReflectionCache.ZPackageType;
            if (t == null) return;

            _ctorEmpty = AccessTools.Constructor(t, Type.EmptyTypes);
            _ctorBytes = AccessTools.Constructor(t, new[] { typeof(byte[]) });

            _writeInt = AccessTools.Method(t, "Write", new[] { typeof(int) });
            _writeString = AccessTools.Method(t, "Write", new[] { typeof(string) });
            _writeByteArray = AccessTools.Method(t, "Write", new[] { typeof(byte[]) });

            _readInt = AccessTools.Method(t, "ReadInt");
            _readByteArray = AccessTools.Method(t, "ReadByteArray", Type.EmptyTypes);
            _readString = AccessTools.Method(t, "ReadString");
            _getArray = AccessTools.Method(t, "GetArray");
            _size = AccessTools.Method(t, "Size");
            _setPos = AccessTools.Method(t, "SetPos", new[] { typeof(int) });
            _getPos = AccessTools.Method(t, "GetPos");
            _loadBytes = AccessTools.Method(t, "Load", new[] { typeof(byte[]) });
        }

        internal static object NewPackage()
        {
            return _ctorEmpty?.Invoke(null) ?? Activator.CreateInstance(ReflectionCache.ZPackageType);
        }

        internal static object NewPackage(byte[] bytes)
        {
            if (_ctorBytes != null) return _ctorBytes.Invoke(new object[] { bytes });
            object pkg = NewPackage();
            _loadBytes?.Invoke(pkg, new object[] { bytes });
            return pkg;
        }

        internal static int Size(object pkg)
        {
            try { return _size != null && pkg != null ? (int)_size.Invoke(pkg, null) : 0; }
            catch { return 0; }
        }

        internal static byte[] GetArray(object pkg)
        {
            try { return _getArray?.Invoke(pkg, null) as byte[] ?? Array.Empty<byte>(); }
            catch { return Array.Empty<byte>(); }
        }

        internal static int GetPos(object pkg)
        {
            try { return _getPos != null ? (int)_getPos.Invoke(pkg, null) : 0; }
            catch { return 0; }
        }

        internal static void SetPos(object pkg, int pos)
        {
            try { _setPos?.Invoke(pkg, new object[] { pos }); }
            catch { }
        }

        internal static void WriteInt(object pkg, int v) => _writeInt.Invoke(pkg, new object[] { v });
        internal static void WriteString(object pkg, string v) => _writeString.Invoke(pkg, new object[] { v ?? string.Empty });
        internal static void WriteByteArray(object pkg, byte[] v) => _writeByteArray.Invoke(pkg, new object[] { v ?? Array.Empty<byte>() });

        internal static int ReadInt(object pkg) => (int)_readInt.Invoke(pkg, null);
        internal static string ReadString(object pkg) => (string)_readString.Invoke(pkg, null);
        internal static byte[] ReadByteArray(object pkg) => _readByteArray.Invoke(pkg, null) as byte[] ?? Array.Empty<byte>();

        internal static bool TryBuildCompressedPackage(object original, out object compressedPackage)
        {
            compressedPackage = null;
            byte[] raw = GetArray(original);
            if (raw == null || raw.Length < Math.Max(64, EffectiveConfig.CompressionThresholdBytes) || raw.Length > MaxDecompressedPackageBytes)
                return false;
            if (LooksCompressed(original))
                return false;

            byte[] compressed = Deflate(raw);
            if (compressed == null || compressed.Length <= 0)
                return false;

            float ratio = compressed.Length / (float)Math.Max(1, raw.Length);
            if (ratio >= EffectiveConfig.CompressionMinUsefulRatio)
                return false;

            object wrapper = NewPackage();
            WriteInt(wrapper, CompressionMagic);
            WriteInt(wrapper, CompressionProtocol);
            WriteInt(wrapper, CompressionAlgoDeflate);
            WriteInt(wrapper, raw.Length);
            WriteByteArray(wrapper, compressed);
            compressedPackage = wrapper;
            return true;
        }

        internal static bool TryDecompressPackage(object maybeCompressed, out object rawPackage)
        {
            rawPackage = maybeCompressed;
            if (maybeCompressed == null) return false;
            if (Size(maybeCompressed) < sizeof(int)) return false;

            int oldPos = GetPos(maybeCompressed);
            try
            {
                SetPos(maybeCompressed, 0);
                if (ReadInt(maybeCompressed) != CompressionMagic)
                    return false;

                int protocol = ReadInt(maybeCompressed);
                int algo = ReadInt(maybeCompressed);
                int originalSize = ReadInt(maybeCompressed);
                byte[] compressed = ReadByteArray(maybeCompressed);

                if (protocol != CompressionProtocol || algo != CompressionAlgoDeflate || originalSize <= 0 || originalSize > MaxDecompressedPackageBytes)
                    throw new InvalidDataException($"Unsupported SkadiNet compression header protocol={protocol}, algo={algo}, size={originalSize}");
                if (compressed == null || compressed.Length <= 0)
                    throw new InvalidDataException("SkadiNet compression payload is empty.");

                byte[] raw = Inflate(compressed, originalSize);
                rawPackage = NewPackage(raw);
                return true;
            }
            finally
            {
                SetPos(maybeCompressed, oldPos);
            }
        }

        internal static bool LooksCompressed(object pkg)
        {
            if (pkg == null) return false;
            int oldPos = GetPos(pkg);
            try
            {
                if (Size(pkg) < 16) return false;
                SetPos(pkg, 0);
                return ReadInt(pkg) == CompressionMagic;
            }
            catch { return false; }
            finally { SetPos(pkg, oldPos); }
        }

        private static byte[] Deflate(byte[] raw)
        {
            using (var output = new MemoryStream())
            {
                using (var ds = new DeflateStream(output, System.IO.Compression.CompressionLevel.Fastest, true))
                    ds.Write(raw, 0, raw.Length);
                return output.ToArray();
            }
        }

        private static byte[] Inflate(byte[] compressed, int expectedSize)
        {
            using (var input = new MemoryStream(compressed))
            using (var ds = new DeflateStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream(Math.Min(expectedSize, 1024 * 1024)))
            {
                var buffer = new byte[InflateBufferBytes];
                int total = 0;
                int read;
                while ((read = ds.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > expectedSize || total > MaxDecompressedPackageBytes)
                        throw new InvalidDataException($"Inflated payload exceeds declared size {expectedSize}.");
                    output.Write(buffer, 0, read);
                }

                byte[] raw = output.ToArray();
                if (raw.Length != expectedSize)
                    throw new InvalidDataException($"Inflated size mismatch expected={expectedSize}, actual={raw.Length}");
                return raw;
            }
        }
    }
}
