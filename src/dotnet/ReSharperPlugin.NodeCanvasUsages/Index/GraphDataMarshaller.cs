using JetBrains.Serialization;
using JetBrains.Util.PersistentMap;
using NodeCanvasUsages.Core.Index;
using NodeCanvasUsages.Core.Model;

namespace ReSharperPlugin.NodeCanvasUsages.Index;

/// <summary>Adapt the platform's primitive and nullable string encoding to the shared cache layout.</summary>
internal static class GraphDataMarshaller
{
    public static readonly IUnsafeMarshaller<GraphFileData> Instance = new UniversalMarshaller<GraphFileData>(
        reader => GraphDataCodec.Read(new Reader(reader)),
        (writer, value) => GraphDataCodec.Write(new Writer(writer), value));

    private sealed class Reader(UnsafeReader reader) : IGraphDataReader
    {
        public bool ReadBoolean() => reader.ReadBoolean();
        public int ReadInt32() => reader.ReadInt32();
        public string? ReadString() => reader.ReadString();
    }

    private sealed class Writer(UnsafeWriter writer) : IGraphDataWriter
    {
        public void Write(bool value) => writer.Write(value);
        public void Write(int value) => writer.Write(value);
        public void Write(string? value) => writer.Write(value);
    }
}
