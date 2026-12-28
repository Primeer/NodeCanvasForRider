using System;
using NodeCanvasUsages.Core.Json;

namespace NodeCanvasUsages.Core.Model;

/// <summary>The serialized identity shared by indexing, resolution and Rename.</summary>
public readonly struct MemberRef : IEquatable<MemberRef>
{
    public MemberRef(string typeName, string memberName, string? paramsInfo, bool isField, string? returnType = null,
                     string? genericArgumentsInfo = null, bool isBinding = false)
    {
        TypeName = typeName;
        MemberName = memberName;
        ParamsInfo = paramsInfo;
        IsField = isField;
        IsBinding = isBinding;
        ReturnType = returnType;
        GenericArgumentsInfo = genericArgumentsInfo;
    }

    public string TypeName { get; }
    public string MemberName { get; }
    public string? ParamsInfo { get; }
    public bool IsField { get; }
    public bool IsBinding { get; }
    public string? ReturnType { get; }
    public string? GenericArgumentsInfo { get; }
    public string PlainMemberName => IsField || IsBinding ? MemberName : GraphUsage.StripAccessorPrefix(MemberName);

    public bool Equals(MemberRef other) =>
        TypeName == other.TypeName && MemberName == other.MemberName && IsField == other.IsField &&
        IsBinding == other.IsBinding &&
        ParamsInfo == other.ParamsInfo && GenericArgumentsInfo == other.GenericArgumentsInfo && ReturnType == other.ReturnType;

    public override bool Equals(object? obj) => obj is MemberRef other && Equals(other);
    public override int GetHashCode() =>
        (TypeName, MemberName, IsField, IsBinding, ParamsInfo, GenericArgumentsInfo, ReturnType).GetHashCode();

    internal static bool TryRead(JsonObject holder, string? holderKey, string key, string value, out MemberRef reference)
    {
        reference = default;
        if (key == GraphScanner.PropertyPathKey)
        {
            var dot = value.LastIndexOf('.');
            if (dot <= 0 || dot == value.Length - 1)
                return false;
            reference = new MemberRef(value.Substring(0, dot), value.Substring(dot + 1), null, false, isBinding: true);
            return true;
        }
        if (key != GraphScanner.Marker)
            return false;
        var parts = value.Split('|');
        if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0)
            return false;
        var field = holderKey == "field" || holder["_paramsInfo"] == null && parts.Length == 2;
        reference = new MemberRef(parts[0], parts[1], field ? null : holder.GetString("_paramsInfo") ?? "", field,
            parts.Length > 2 ? parts[2] : null, holder.GetString("_genericArgumentsInfo"));
        return true;
    }

    internal string Rename(string value, string newName)
    {
        var end = TypeName.Length + 1 + MemberName.Length;
        return value.Substring(0, end - PlainMemberName.Length) + newName + value.Substring(end);
    }
}
