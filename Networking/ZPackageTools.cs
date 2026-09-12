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
        private static Func<object, object> _getArrayReader;
        private static Func<object, int> _sizeReader;
        private static Func<object, int> _getPosReader;

        internal static bool Ready { get; private set; }

        internal static void Initialize()
        {
            Ready = false;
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

            _getArrayReader = ReflectionDelegateFactory.BoxedInstanceMethod(_getArray);
            _sizeReader = ReflectionDelegateFactory.Int32InstanceMethod(_size);
            _getPosReader = ReflectionDelegateFactory.Int32InstanceMethod(_getPos);

            Ready =
                _ctorEmpty != null &&
                _ctorBytes != null &&
                _writeInt != null &&
                _writeString != null &&
                _writeByteArray != null &&
                _readInt != null &&
                _readString != null &&
                _readByteArray != null &&
                _getArray != null &&
                _size != null &&
                _setPos != null &&
                _getPos != null;
        }

        internal static object NewPackage()
        {
            if (!Ready) throw new InvalidOperationException("ZPackage reflection is not ready.");
            return _ctorEmpty.Invoke(null);
        }

        internal static object NewPackage(byte[] bytes)
        {
            if (!Ready) throw new InvalidOperationException("ZPackage reflection is not ready.");
            return _ctorBytes.Invoke(new object[] { bytes });
        }

        internal static int Size(object pkg)
        {
            try
            {
                if (pkg == null || _size == null) return 0;
                if (_sizeReader != null)
                {
                    try { return _sizeReader(pkg); }
                    catch { }
                }
                return (int)_size.Invoke(pkg, null);
            }
            catch { return 0; }
        }

        internal static byte[] GetArray(object pkg)
        {
            try
            {
                if (pkg == null || _getArray == null) return Array.Empty<byte>();
                if (_getArrayReader != null)
                {
                    try { return _getArrayReader(pkg) as byte[] ?? Array.Empty<byte>(); }
                    catch { }
                }
                return _getArray.Invoke(pkg, null) as byte[] ?? Array.Empty<byte>();
            }
            catch { return Array.Empty<byte>(); }
        }

        internal static int GetPos(object pkg)
        {
            try
            {
                if (pkg == null || _getPos == null) return 0;
                if (_getPosReader != null)
                {
                    try { return _getPosReader(pkg); }
                    catch { }
                }
                return (int)_getPos.Invoke(pkg, null);
            }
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
            if (!Ready) return false;

            int size = Size(original);
            if (size < Math.Max(64, EffectiveConfig.CompressionThresholdBytes) || size > MaxDecompressedPackageBytes)
                return false;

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
            if (!Ready || maybeCompressed == null) return false;
            if (Size(maybeCompressed) < sizeof(int) * 5) return false;

            int oldPos = GetPos(maybeCompressed);
            try
            {
                SetPos(maybeCompressed, 0);
                if (ReadInt(maybeCompressed) != CompressionMagic)
                    return false;

                int protocol = ReadInt(maybeCompressed);
                int algo = ReadInt(maybeCompressed);
                int originalSize = ReadInt(maybeCompressed);

                int lengthPosition = GetPos(maybeCompressed);
                int compressedSize = ReadInt(maybeCompressed);
                int remaining = Size(maybeCompressed) - GetPos(maybeCompressed);
                if (compressedSize <= 0 ||
                    compressedSize > remaining ||
                    compressedSize > MaxDecompressedPackageBytes)
                    throw new InvalidDataException($"Invalid SkadiNet compressed payload length {compressedSize}, remaining={remaining}.");

                SetPos(maybeCompressed, lengthPosition);
                byte[] compressed = ReadByteArray(maybeCompressed);

                if (protocol != CompressionProtocol || algo != CompressionAlgoDeflate || originalSize <= 0 || originalSize > MaxDecompressedPackageBytes)
                    throw new InvalidDataException($"Unsupported SkadiNet compression header protocol={protocol}, algo={algo}, size={originalSize}");
                if (compressed == null || compressed.Length != compressedSize)
                    throw new InvalidDataException($"SkadiNet compression payload length mismatch expected={compressedSize}, actual={compressed?.Length ?? 0}.");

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
            if (!Ready || pkg == null) return false;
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
