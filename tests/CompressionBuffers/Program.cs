using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using SkadiNet;

internal static class Program
{
    private static Type Package;
    private static int Assertions;
    private static string Managed;
    private static string Core;

    private static int Main(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: CompressionBuffers.exe <original Managed directory> <BepInEx core directory>");
            return 2;
        }
        Managed = Path.GetFullPath(args[0]);
        Core = Path.GetFullPath(args[1]);
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        try
        {
            Package = Assembly.LoadFrom(Path.Combine(Managed, "assembly_valheim.dll")).GetType("ZPackage", true);
            ReflectionCache.ZPackageType = Package;
            Test();
            Console.WriteLine($"PASS: {Assertions} compression buffer assertions; original MVID={Package.Module.ModuleVersionId}.");
            Console.WriteLine("Original ZPackage serialization and linked production helpers executed; no game or socket was started.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static Assembly Resolve(object sender, ResolveEventArgs args)
    {
        string name = new AssemblyName(args.Name).Name + ".dll";
        foreach (string directory in new[] { Managed, Core })
        {
            string file = Path.Combine(directory, name);
            if (File.Exists(file)) return Assembly.LoadFrom(file);
        }
        return null;
    }

    private static void Check(bool condition, string name)
    {
        Assertions++;
        if (!condition) throw new InvalidOperationException("FAILED: " + name);
    }

    private static object New(byte[] bytes) => Activator.CreateInstance(Package, new object[] { bytes });
    private static object Empty() => Activator.CreateInstance(Package);
    private static byte[] Bytes(object package) => (byte[])Package.GetMethod("GetArray").Invoke(package, null);
    private static MemoryStream Stream(object package) => (MemoryStream)Package.GetField("m_stream", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(package);
    private static void Position(object package, int position) => Package.GetMethod("SetPos").Invoke(package, new object[] { position });
    private static int Position(object package) => (int)Package.GetMethod("GetPos").Invoke(package, null);
    private static void ReplaceStream(object package, MemoryStream stream)
    {
        Package.GetField("m_stream", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(package, stream);
        Package.GetMethod("SetWriter").Invoke(package, new object[] { new BinaryWriter(stream) });
        Package.GetMethod("SetReader").Invoke(package, new object[] { new BinaryReader(stream) });
    }

    private static byte[] Payload(int count)
    {
        byte[] result = new byte[count];
        for (int i = 0; i < count; i++) result[i] = (byte)(i % 17);
        return result;
    }

    private static byte[] Deflate(byte[] bytes)
    {
        using (var output = new MemoryStream())
        {
            using (var compressor = new DeflateStream(output, CompressionLevel.Fastest, true))
                compressor.Write(bytes, 0, bytes.Length);
            return output.ToArray();
        }
    }

    private static byte[] Frame(byte[] raw, int? declaredSize = null, int protocol = 1, int algorithm = 1)
    {
        using (var output = new MemoryStream())
        using (var writer = new BinaryWriter(output))
        {
            byte[] compressed = Deflate(raw);
            writer.Write(ZPackageTools.CompressionMagic);
            writer.Write(protocol);
            writer.Write(algorithm);
            writer.Write(declaredSize ?? raw.Length);
            writer.Write(compressed.Length);
            writer.Write(compressed);
            return output.ToArray();
        }
    }

    private static void Test()
    {
        ZPackageTools.Initialize();
        Check(ZPackageTools.Ready, "original metadata preparation");
        foreach (string name in new[] { "m_stream", "m_reader", "m_writer" })
            Check(Package.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.IsPrivate == true, "original private field " + name);

        foreach (int length in new[] { 64, 4096, 81920, 1024 * 1024, 1024 * 1024 + 1, 2 * 1024 * 1024 + 37 })
        {
            byte[] data = Payload(length);
            object source = New(data);
            Position(source, 7);
            Check(ZPackageTools.TryBuildCompressedPackage(source, out object wrapper), "compress accepted " + length);
            Check(Bytes(wrapper).SequenceEqual(Frame(data)), "same wire bytes as prior codec " + length);
            Check(Position(source) == 7, "send position unchanged " + length);
            Position(wrapper, 9);
            Check(ZPackageTools.TryDecompressPackage(wrapper, out object decoded), "decode accepted " + length);
            Check(Bytes(decoded).SequenceEqual(data), "round trip " + length);
            Check(Position(wrapper) == 9 && Position(decoded) == 0, "receive positions " + length);
            Check(!ReferenceEquals(Stream(source).GetBuffer(), Stream(wrapper).GetBuffer()) &&
                !ReferenceEquals(Stream(wrapper).GetBuffer(), Stream(decoded).GetBuffer()), "independent final buffers " + length);
            Stream(source).GetBuffer()[0] ^= 255;
            Check(Bytes(decoded).SequenceEqual(data), "source mutation cannot change decoded data " + length);
        }

        object tiny = New(new byte[63]);
        Check(!ZPackageTools.TryBuildCompressedPackage(tiny, out _), "small package bypass");
        byte[] random = new byte[1024]; new Random(9).NextBytes(random);
        Check(!ZPackageTools.TryBuildCompressedPackage(New(random), out _), "unhelpful ratio bypass");
        object alreadyCompressed = New(Frame(Payload(4096)));
        Check(!ZPackageTools.TryBuildCompressedPackage(alreadyCompressed, out _), "double compression bypass");
        object plain = New(Payload(100)); Position(plain, 11);
        Check(!ZPackageTools.TryDecompressPackage(plain, out object unchanged) && ReferenceEquals(plain, unchanged) && Position(plain) == 11,
            "plain packet and position preserved");

        byte[] segmentData = Payload(8096);
        byte[] padded = new byte[segmentData.Length + 61];
        Buffer.BlockCopy(segmentData, 0, padded, 31, segmentData.Length);
        object segmentSource = Empty();
        ReplaceStream(segmentSource, new MemoryStream(padded, 31, segmentData.Length, true, true));
        Position(segmentSource, 3);
        Check(ZPackageTools.TryBuildCompressedPackage(segmentSource, out object segmentWrapper), "offset source accepted");
        Check(Bytes(segmentWrapper).SequenceEqual(Frame(segmentData)) && Position(segmentSource) == 3, "offset and count honored");
        byte[] frame = Frame(segmentData);
        byte[] paddedFrame = new byte[frame.Length + 51]; Buffer.BlockCopy(frame, 0, paddedFrame, 19, frame.Length);
        object segmentInput = Empty(); ReplaceStream(segmentInput, new MemoryStream(paddedFrame, 19, frame.Length, true, true));
        Position(segmentInput, 13);
        Check(ZPackageTools.TryDecompressPackage(segmentInput, out object segmentDecoded), "offset compressed source accepted");
        Check(Bytes(segmentDecoded).SequenceEqual(segmentData) && Position(segmentInput) == 13, "offset receive restored");

        object hiddenSource = Empty(); ReplaceStream(hiddenSource, new MemoryStream(segmentData, true));
        Check(ZPackageTools.TryBuildCompressedPackage(hiddenSource, out object hiddenWrapper) && Bytes(hiddenWrapper).SequenceEqual(frame), "nonexposable send fallback");
        object hiddenInput = Empty(); ReplaceStream(hiddenInput, new MemoryStream(frame, true));
        Position(hiddenInput, 2);
        Check(ZPackageTools.TryDecompressPackage(hiddenInput, out object hiddenDecoded) && Bytes(hiddenDecoded).SequenceEqual(segmentData) && Position(hiddenInput) == 2,
            "nonexposable receive fallback");

        object customSource = New(segmentData);
        var customWriter = new CountingWriter(Stream(customSource));
        Package.GetMethod("SetWriter").Invoke(customSource, new object[] { customWriter });
        Check(ZPackageTools.TryBuildCompressedPackage(customSource, out object customWrapper) && Bytes(customWrapper).SequenceEqual(frame) && customWriter.Flushes > 0,
            "custom writer uses original flush path");
        object customInput = New(frame);
        var customReader = new CountingReader(Stream(customInput));
        Package.GetMethod("SetReader").Invoke(customInput, new object[] { customReader });
        Position(customInput, 3);
        Check(ZPackageTools.TryDecompressPackage(customInput, out object customDecoded) && customReader.ByteReads > 0 &&
            Bytes(customDecoded).SequenceEqual(segmentData) && Position(customInput) == 3, "custom reader receives byte-array read");

        FieldInfo accessor = typeof(ZPackageTools).GetField("_streamReader", BindingFlags.Static | BindingFlags.NonPublic);
        object savedAccessor = accessor.GetValue(null); accessor.SetValue(null, null);
        try
        {
            Check(ZPackageTools.TryBuildCompressedPackage(New(segmentData), out object fallbackCompressed) && Bytes(fallbackCompressed).SequenceEqual(frame), "missing accessors send fallback");
            Check(ZPackageTools.TryDecompressPackage(New(frame), out object fallbackDecoded) && Bytes(fallbackDecoded).SequenceEqual(segmentData), "missing accessors output fallback");
        }
        finally { accessor.SetValue(null, savedAccessor); }

        Reject(Frame(segmentData, segmentData.Length - 1), "overflow beyond declared output");
        Reject(Frame(segmentData, segmentData.Length + 1), "short output");
        Reject(Frame(segmentData, 0), "zero output declaration");
        Reject(Frame(segmentData, 64 * 1024 * 1024 + 1), "output limit");
        Reject(Frame(segmentData, protocol: 2), "protocol");
        Reject(Frame(segmentData, algorithm: 2), "algorithm");
        byte[] tooLong = frame.ToArray(); Buffer.BlockCopy(BitConverter.GetBytes(frame.Length), 0, tooLong, 16, 4);
        Reject(tooLong, "payload exceeds remaining bytes");
        byte[] zeroLength = frame.ToArray(); Array.Clear(zeroLength, 16, 4); Reject(zeroLength, "empty compressed payload");
        byte[] invalid = frame.Take(20).Concat(new byte[] { 255, 255, 255 }).ToArray();
        Buffer.BlockCopy(BitConverter.GetBytes(3), 0, invalid, 16, 4); Reject(invalid, "invalid deflate data");

        byte[] chunkedData = Payload(1024 * 1024 + 37);
        using (var input = new ChunkedStream(chunkedData, 37))
        using (var output = new MemoryStream())
        {
            ZPackageTools.InflateInto(input, output, chunkedData.Length);
            Check(output.ToArray().SequenceEqual(chunkedData), "partial reads across output growth");
            Check(output.Position == 0 && input.BytesRead == chunkedData.Length, "partial-read positions and bytes");
        }
        using (var input = new ChunkedStream(new byte[] { 1, 2, 3 }, 1))
        using (var output = new MemoryStream())
        {
            CheckThrows(() => ZPackageTools.InflateInto(input, output, 64 * 1024 * 1024), "large false declaration");
            Check(output.Capacity <= 1024 * 1024, "large declaration does not allocate full claimed size");
        }
        using (var input = new ChunkedStream(new byte[10000], 41))
        using (var output = new MemoryStream())
        {
            CheckThrows(() => ZPackageTools.InflateInto(input, output, 100), "bounded output probe");
            Check(input.BytesRead == 101, "only one overflow byte consumed");
        }

        object nestedSource = New(segmentData);
        bool nestedRan = false;
        var reentrantWriter = new ReentrantWriter(Stream(nestedSource), () =>
        {
            if (!ZPackageTools.TryBuildCompressedPackage(New(Payload(7000)), out object nested) ||
                !ZPackageTools.TryDecompressPackage(nested, out object nestedRaw) || !Bytes(nestedRaw).SequenceEqual(Payload(7000)))
                throw new InvalidOperationException("Nested compression corrupted data");
            nestedRan = true;
        });
        Package.GetMethod("SetWriter").Invoke(nestedSource, new object[] { reentrantWriter });
        Check(ZPackageTools.TryBuildCompressedPackage(nestedSource, out object outer) && nestedRan && Bytes(outer).SequenceEqual(frame), "reentrant fallback does not share scratch state");

        Task[] tasks = Enumerable.Range(0, 8).Select(index => Task.Run(() =>
        {
            byte[] data = Payload(4096 + index * 193);
            for (int repeat = 0; repeat < 10; repeat++)
                if (!ZPackageTools.TryBuildCompressedPackage(New(data), out object packed) ||
                    !ZPackageTools.TryDecompressPackage(packed, out object unpacked) || !Bytes(unpacked).SequenceEqual(data))
                    throw new InvalidOperationException("Concurrent buffer corruption");
        })).ToArray();
        Task.WaitAll(tasks);
        Check(true, "80 concurrent independent round trips");
    }

    private static void Reject(byte[] frame, string reason)
    {
        object input = New(frame); Position(input, 7);
        CheckThrows(() => ZPackageTools.TryDecompressPackage(input, out _), reason);
        Check(Position(input) == 7, "error restores source position: " + reason);
    }

    private static void CheckThrows(Action action, string reason)
    {
        bool threw = false;
        try { action(); }
        catch (InvalidDataException) { threw = true; }
        catch (IOException) { threw = true; }
        Check(threw, "reject " + reason);
    }

    private sealed class CountingWriter : BinaryWriter
    {
        internal int Flushes;
        internal CountingWriter(Stream stream) : base(stream) { }
        public override void Flush() { Flushes++; base.Flush(); }
    }

    private sealed class CountingReader : BinaryReader
    {
        internal int ByteReads;
        internal CountingReader(Stream stream) : base(stream) { }
        public override byte[] ReadBytes(int count) { ByteReads++; return base.ReadBytes(count); }
    }

    private sealed class ReentrantWriter : BinaryWriter
    {
        private readonly Action _nested;
        private bool _ran;
        internal ReentrantWriter(Stream stream, Action nested) : base(stream) { _nested = nested; }
        public override void Flush()
        {
            if (!_ran) { _ran = true; _nested(); }
            base.Flush();
        }
    }

    private sealed class ChunkedStream : MemoryStream
    {
        private readonly int _chunk;
        internal int BytesRead;
        internal ChunkedStream(byte[] bytes, int chunk) : base(bytes) { _chunk = chunk; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, Math.Min(_chunk, count));
            BytesRead += read;
            return read;
        }
        public override int ReadByte()
        {
            int value = base.ReadByte();
            if (value >= 0) BytesRead++;
            return value;
        }
    }
}

namespace SkadiNet
{
    internal static class ReflectionCache { internal static Type ZPackageType; }
    internal static class EffectiveConfig
    {
        internal static int CompressionThresholdBytes => 64;
        internal static float CompressionMinUsefulRatio => 0.95f;
    }
}
