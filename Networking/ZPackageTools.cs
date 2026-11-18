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
        private const int InitialInflateCapacity = 1024 * 1024;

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
        private static Func<object, object> _streamReader;
        private static Func<object, object> _writerReader;
        private static Func<object, object> _readerReader;

        internal static bool Ready { get; private set; }

        internal static void Initialize()
        {
            Ready = false;
            _streamReader = null;
            _writerReader = null;
            _readerReader = null;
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

            // Optional fast path. Failure to access the original private fields keeps the
            // existing public serialization path instead of disabling compression.
            FieldInfo stream = AccessTools.Field(t, "m_stream");
            FieldInfo writer = AccessTools.Field(t, "m_writer");
            FieldInfo reader = AccessTools.Field(t, "m_reader");
            if (stream?.FieldType == typeof(MemoryStream) && writer?.FieldType == typeof(BinaryWriter) &&
                reader?.FieldType == typeof(BinaryReader))
            {
                _streamReader = ReflectionDelegateFactory.BoxedFieldGetter(stream);
                _writerReader = ReflectionDelegateFactory.BoxedFieldGetter(writer);
                _readerReader = ReflectionDelegateFactory.BoxedFieldGetter(reader);
            }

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
                if (_sizeReader != null) return _sizeReader(pkg);
                return (int)_size.Invoke(pkg, null);
            }
            catch { return 0; }
        }

        internal static byte[] GetArray(object pkg)
        {
            try
            {
                if (pkg == null || _getArray == null) return Array.Empty<byte>();
                if (_getArrayReader != null) return _getArrayReader(pkg) as byte[] ?? Array.Empty<byte>();
                return _getArray.Invoke(pkg, null) as byte[] ?? Array.Empty<byte>();
            }
            catch { return Array.Empty<byte>(); }
        }

        internal static int GetPos(object pkg)
        {
            try
            {
                if (pkg == null || _getPos == null) return 0;
                if (_getPosReader != null) return _getPosReader(pkg);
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

            ArraySegment<byte> raw;
            if (!TryGetReadableBuffer(original, out raw))
                raw = new ArraySegment<byte>(GetArray(original));
            if (raw.Count < Math.Max(64, EffectiveConfig.CompressionThresholdBytes) || raw.Count > MaxDecompressedPackageBytes)
                return false;
            if (LooksCompressed(original))
                return false;

            // Keep this stream private to the call. The wrapper receives its own copy
            // before disposal; no pooled or borrowed bytes escape to the socket queue.
            using (var output = new MemoryStream())
            {
                using (var deflater = new DeflateStream(output, CompressionLevel.Fastest, true))
                    deflater.Write(raw.Array, raw.Offset, raw.Count);
                if (!output.TryGetBuffer(out ArraySegment<byte> compressed) || compressed.Count == 0)
                    return false;
                if (compressed.Count / (float)raw.Count >= EffectiveConfig.CompressionMinUsefulRatio)
                    return false;

                object wrapper = NewPackage();
                WriteInt(wrapper, CompressionMagic);
                WriteInt(wrapper, CompressionProtocol);
                WriteInt(wrapper, CompressionAlgoDeflate);
                WriteInt(wrapper, raw.Count);
                WriteByteSegment(wrapper, compressed);
                compressedPackage = wrapper;
                return true;
            }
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
                if (protocol != CompressionProtocol || algo != CompressionAlgoDeflate || originalSize <= 0 || originalSize > MaxDecompressedPackageBytes)
                    throw new InvalidDataException($"Unsupported SkadiNet compression header protocol={protocol}, algo={algo}, size={originalSize}");

                int lengthPosition = GetPos(maybeCompressed);
                int compressedSize = ReadInt(maybeCompressed);
                int remaining = Size(maybeCompressed) - GetPos(maybeCompressed);
                if (compressedSize <= 0 ||
                    compressedSize > remaining ||
                    compressedSize > MaxDecompressedPackageBytes)
                    throw new InvalidDataException($"Invalid SkadiNet compressed payload length {compressedSize}, remaining={remaining}.");

                ArraySegment<byte> compressed;
                int payloadPosition = GetPos(maybeCompressed);
                if (TryGetReadableBuffer(maybeCompressed, out ArraySegment<byte> packet) && payloadPosition >= 0 &&
                    payloadPosition <= packet.Count && compressedSize <= packet.Count - payloadPosition)
                {
                    compressed = new ArraySegment<byte>(packet.Array, packet.Offset + payloadPosition, compressedSize);
                }
                else
                {
                    // Custom readers/streams retain the public ZPackage semantics.
                    SetPos(maybeCompressed, lengthPosition);
                    byte[] copied = ReadByteArray(maybeCompressed);
                    if (copied.Length != compressedSize)
                        throw new InvalidDataException($"SkadiNet compression payload length mismatch expected={compressedSize}, actual={copied.Length}.");
                    compressed = new ArraySegment<byte>(copied);
                }

                rawPackage = InflatePackage(compressed, originalSize);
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

        private static bool TryGetOrdinaryStream(object package, out MemoryStream stream, out BinaryWriter writer)
        {
            stream = null;
            writer = null;
            if (package == null || _streamReader == null || _writerReader == null || _readerReader == null)
                return false;
            stream = _streamReader(package) as MemoryStream;
            writer = _writerReader(package) as BinaryWriter;
            var reader = _readerReader(package) as BinaryReader;
            return stream?.GetType() == typeof(MemoryStream) && writer?.GetType() == typeof(BinaryWriter) &&
                reader?.GetType() == typeof(BinaryReader) && ReferenceEquals(writer.BaseStream, stream) &&
                ReferenceEquals(reader.BaseStream, stream);
        }

        private static bool TryGetReadableBuffer(object package, out ArraySegment<byte> bytes)
        {
            bytes = default;
            if (!TryGetOrdinaryStream(package, out MemoryStream stream, out BinaryWriter writer))
                return false;
            // Match GetArray's flush order without advancing the source position.
            writer.Flush();
            stream.Flush();
            return stream.TryGetBuffer(out bytes);
        }

        private static void WriteByteSegment(object package, ArraySegment<byte> bytes)
        {
            if (TryGetOrdinaryStream(package, out MemoryStream stream, out BinaryWriter writer) &&
                stream.TryGetBuffer(out ArraySegment<byte> destination) && !ReferenceEquals(destination.Array, bytes.Array))
            {
                writer.Write(bytes.Count);
                writer.Write(bytes.Array, bytes.Offset, bytes.Count);
                return;
            }
            byte[] copy = new byte[bytes.Count];
            Buffer.BlockCopy(bytes.Array, bytes.Offset, copy, 0, bytes.Count);
            WriteByteArray(package, copy);
        }

        private static object InflatePackage(ArraySegment<byte> compressed, int expectedSize)
        {
            using (var input = new MemoryStream(compressed.Array, compressed.Offset, compressed.Count, false))
            using (var inflater = new DeflateStream(input, CompressionMode.Decompress))
            {
                object result = NewPackage();
                if (TryGetOrdinaryStream(result, out MemoryStream output, out _) && output.Length == 0 &&
                    output.Position == 0 && output.CanWrite && output.TryGetBuffer(out _))
                {
                    // Inflate into the final package's own stream. It stays private until
                    // exact-size validation succeeds, including the one-byte overflow probe.
                    InflateInto(inflater, output, expectedSize);
                    return result;
                }

                using (var fallback = new MemoryStream())
                {
                    InflateInto(inflater, fallback, expectedSize);
                    return NewPackage(fallback.ToArray());
                }
            }
        }

        internal static void InflateInto(Stream decompressed, MemoryStream output, int expectedSize)
        {
            if (expectedSize <= 0 || expectedSize > MaxDecompressedPackageBytes)
                throw new InvalidDataException($"Invalid inflated payload size {expectedSize}.");

            // Do not allocate a claimed 64 MiB up front for a tiny malformed packet.
            // Grow only after another byte actually arrives, like the previous streaming path.
            output.SetLength(Math.Min(expectedSize, InitialInflateCapacity));
            int total = 0;
            while (total < expectedSize)
            {
                if (!output.TryGetBuffer(out ArraySegment<byte> bytes))
                    throw new InvalidOperationException("Inflate output must expose its private buffer.");
                if (total == bytes.Count)
                {
                    int next = decompressed.ReadByte();
                    if (next < 0)
                        throw new InvalidDataException($"Inflated size mismatch expected={expectedSize}, actual={total}.");
                    output.SetLength(Math.Min(expectedSize, Math.Max(total + 1, total * 2)));
                    if (!output.TryGetBuffer(out bytes))
                        throw new InvalidOperationException("Inflate output must expose its private buffer.");
                    bytes.Array[bytes.Offset + total++] = (byte)next;
                }
                int read = decompressed.Read(bytes.Array, bytes.Offset + total, bytes.Count - total);
                if (read == 0 && total != expectedSize)
                    throw new InvalidDataException($"Inflated size mismatch expected={expectedSize}, actual={total}.");
                total += read;
            }
            if (decompressed.ReadByte() != -1)
                throw new InvalidDataException($"Inflated payload exceeds declared size {expectedSize}.");
            output.Position = 0;
        }
    }
}
