using System.Collections.Generic;
using System.IO;
using NodeCanvasUsages.Core.Model;

namespace NodeCanvasUsages.Core.Index;

public interface IGraphDataWriter
{
    void Write(bool value);
    void Write(int value);
    void Write(string? value);
}

public interface IGraphDataReader
{
    bool ReadBoolean();
    int ReadInt32();
    string? ReadString();
}

/// <summary>Persistent file layout. Increment the version for schema or scanner output changes.</summary>
public static class GraphDataCodec
{
    public const int FormatVersion = 7;

    public static void Write(IGraphDataWriter writer, GraphFileData value)
    {
        writer.Write(value.IsGraphFile);
        writer.Write(value.Usages.Count);
        foreach (var u in value.Usages)
        {
            writer.Write(u.GraphName);
            writer.Write((int)u.GraphKind);
            writer.Write(u.BoundOwner);
            writer.Write(u.NodeIndex);
            writer.Write(u.OwnerLabel);
            writer.Write(u.NodeTitle);
            writer.Write((int)u.Kind);
            writer.Write(u.TypeName);
            writer.Write(u.MemberName);
            writer.Write(u.ReturnType);
            writer.Write(u.ParamsInfo);
            writer.Write(u.Agent);
            writer.Write(u.TaskType);
            writer.Write(u.IsWrite);
            writer.Write(u.MissingType);
            writer.Write(u.Offset);
            writer.Write(u.GenericArgumentsInfo);
        }

        writer.Write(value.TypeNames.Count);
        foreach (var name in value.TypeNames)
            writer.Write(name);
    }

    public static GraphFileData Read(IGraphDataReader reader)
    {
        var isGraphFile = reader.ReadBoolean();
        var count = ReadCount(reader);
        var usages = new List<GraphUsage>();
        for (var i = 0; i < count; i++)
        {
            usages.Add(new GraphUsage(
                graphName: reader.ReadString()!,
                graphKind: (GraphKind)reader.ReadInt32(),
                boundOwner: reader.ReadString(),
                nodeIndex: reader.ReadInt32(),
                ownerLabel: reader.ReadString()!,
                nodeTitle: reader.ReadString()!,
                kind: (UsageKind)reader.ReadInt32(),
                typeName: reader.ReadString()!,
                memberName: reader.ReadString()!,
                returnType: reader.ReadString(),
                paramsInfo: reader.ReadString(),
                agent: reader.ReadString(),
                taskType: reader.ReadString()!,
                isWrite: reader.ReadBoolean(),
                missingType: reader.ReadString(),
                offset: reader.ReadInt32(),
                genericArgumentsInfo: reader.ReadString()));
        }

        var typeCount = ReadCount(reader);
        var typeNames = new List<string>();
        for (var i = 0; i < typeCount; i++)
            typeNames.Add(reader.ReadString()!);

        return isGraphFile ? new GraphFileData(usages, typeNames) : GraphFileData.Empty;
    }

    private static int ReadCount(IGraphDataReader reader)
    {
        var count = reader.ReadInt32();
        return count >= 0 ? count : throw new InvalidDataException("Negative graph index entry count");
    }
}
