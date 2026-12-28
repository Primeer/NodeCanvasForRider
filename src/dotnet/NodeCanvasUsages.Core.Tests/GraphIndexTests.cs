using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NodeCanvasUsages.Core.Index;
using NodeCanvasUsages.Core.Model;
using NUnit.Framework;

namespace NodeCanvasUsages.Core.Tests;

[TestFixture]
public class GraphIndexTests
{
    private static GraphFileData Data(string json) =>
        GraphScanner.ScanFile("  _serializedGraph: '" + json + "'", "a.asset", e => Assert.Fail(e.Message));

    [Test]
    public void ReplacingAFileDropsOnlyItsOldReferences()
    {
        var index = new GraphIndex<string>();
        var data = Data("""{"nodes":[{"_baseInfo":"Game.Bot, Game|get_Ready|System.Boolean"},{"_baseInfo":"Game.Bot|Ready"}]}""");
        Assert.That(index.Replace("a", GraphFileData.Empty), Is.False);
        Assert.That(index.ModificationCount, Is.Zero);
        index.Replace("a", data);
        index.Replace("b", data);
        var snapshot = index.GetByMemberName("Ready");
        Assert.That(snapshot, Has.Count.EqualTo(4));
        Assert.That(index.GetByTypeName("Game.Bot"), Has.Count.EqualTo(4));
        index.Replace("a", Data("""{"_baseInfo":"Demo.Bot|Go|System.Void"}"""));
        Assert.That(snapshot, Has.Count.EqualTo(4));
        Assert.That(index.GetByMemberName("Ready").Select(e => e.SourceFile), Is.EqualTo(new[] { "b", "b" }));
        Assert.That(index.GetTypeNamesByShortName("Bot"), Has.Count.EqualTo(2));
        Assert.That(index.GetByTypeName("Game.Bot"), Has.Count.EqualTo(2));
        Assert.That(index.HasMemberName("Go"), Is.True);
        Assert.That(index.Drop("a"), Is.True);
        Assert.That(index.Drop("a"), Is.False);
        Assert.That(index.HasMemberName("Go"), Is.False);
        Assert.That(index.GetTypeNamesByShortName("Bot").Single().Files, Is.EqualTo(new[] { "b" }));
        Assert.That(index.Replace("b", GraphFileData.Empty), Is.True);
        Assert.That(index.HasTypes, Is.False);
        Assert.That(index.Clear(), Is.False);
        Assert.That(index.ModificationCount, Is.EqualTo(5));
    }

    [Test]
    public void TypeCandidatesIncludeNestedNamesAndArgumentsOnly()
    {
        var index = new GraphIndex<int>();
        index.Replace(1, Data("""{"_type":"Game.Bot+Sensor"}"""));
        index.Replace(2, Data("""{"_type":"Game.Botany","_name":"Game.Bot"}"""));
        index.Replace(3, Data("""{"_type":"GameX.Bot, Game.Bot"}"""));
        index.Replace(4, Data("""{"_type":"List`1[[Game.Bot, Game]]","_paramsInfo":"Game.Bot+Sensor"}"""));
        index.Replace(5, Data("""{"_type":"Game.Sub.Bot"}"""));
        Assert.That(index.FilesForTypeChange(GraphRename.Type("Game.Bot", "Game.Unit")), Is.EquivalentTo(new[] { 1, 4 }));
        Assert.That(index.FilesForTypeChange(GraphRename.Type("Game", "Other", true)), Is.EquivalentTo(new[] { 1, 2, 4, 5 }));
        Assert.That(index.FilesForTypeChange(GraphRename.Type("Game.Bot", "Other", true)), Is.Empty);
        Assert.That(index.Clear(), Is.True);
        Assert.That(index.FilesForTypeChange(GraphRename.Type("Game", "Other", true)), Is.Empty);
    }

    [Test]
    public void ReadersNeverSeePartiallyReplacedFiles()
    {
        var index = new GraphIndex<int>();
        var data = Data("""{"nodes":[{"_baseInfo":"Bot|Run"},{"_baseInfo":"Bot|Run"}]}""");
        Parallel.For(0, 500, i =>
        {
            index.Replace(i % 8, data);
            var snapshot = index.GetByMemberName("Run");
            Assert.That(snapshot.GroupBy(x => x.SourceFile).All(g => g.Count() == 2), Is.True);
            index.Drop(i % 8);
        });
        Assert.That(index.GetByMemberName("Run"), Is.Empty);
    }

    [Test]
    public void FileLayoutRoundTripsAllFields()
    {
        var usage = new GraphUsage("Пример", GraphKind.StateMachine, "Go", 5, "#5->#0", "Fight", UsageKind.Set,
            "Demo.Bot", "set_Score", "System.Void", "System.Int32", "self", "SetProperty", true, "Missing", 311,
            "Game.Bot");
        var files = new[]
        {
            GraphFileData.Empty, Data("""{"_type":"Demo.Bot"}"""), Data("""{"_baseInfo":"Bot|speed"}"""),
            new GraphFileData(new[] { usage }, new[] { "Demo.Bot", "Game.Bot" })
        };
        var stream = new Tokens();
        foreach (var file in files)
            GraphDataCodec.Write(stream, file);
        foreach (var file in files)
        {
            var copy = GraphDataCodec.Read(stream);
            Assert.That(copy.IsGraphFile, Is.EqualTo(file.IsGraphFile));
            Assert.That(copy.TypeNames, Is.EqualTo(file.TypeNames));
            Assert.That(copy.Usages.Count, Is.EqualTo(file.Usages.Count));
            for (var i = 0; i < file.Usages.Count; i++)
            foreach (var property in typeof(GraphUsage).GetProperties())
                Assert.That(property.GetValue(copy.Usages[i]), Is.EqualTo(property.GetValue(file.Usages[i])), property.Name);
        }
        Assert.That(stream.Values, Is.Empty);
        stream.Write(true);
        stream.Write(-1);
        Assert.Throws<InvalidDataException>(() => GraphDataCodec.Read(stream));
    }

    private sealed class Tokens : IGraphDataWriter, IGraphDataReader
    {
        public Queue<object?> Values { get; } = new();
        public void Write(bool value) => Values.Enqueue(value);
        public void Write(int value) => Values.Enqueue(value);
        public void Write(string? value) => Values.Enqueue(value);
        public bool ReadBoolean() => (bool)Values.Dequeue()!;
        public int ReadInt32() => (int)Values.Dequeue()!;
        public string? ReadString() => (string?)Values.Dequeue();
    }

    [TestCase("Game.Bot, Game", "Game.Bot")]
    [TestCase("Bot,Assembly-CSharp,Version=1.0.0.0", "Bot")]
    [TestCase("Pair`2[[A[,], Asm],[B, B.Asm, Version=1.0, Culture=neutral]]&", "Pair`2[[A[,]],[B]]&")]
    [TestCase("List`1[[List`1[[A, Asm]], Lib]], Lib", "List`1[[List`1[[A]]]]")]
    [TestCase("Pair`2[A,B][,,]", "Pair`2[A,B][,,]")]
    public void QualifiersAreRemovedWithoutLosingGenericArgumentsOrArrayRank(string input, string expected) =>
        Assert.That(ClrTypeNames.StripAssemblies(input), Is.EqualTo(expected));

    [Test]
    public void ConstructedArgumentsRetainNestedStructure()
    {
        const string name = "Demo.Pair`2[[List`1[[Game.Bot[,], Game]], Lib],[Demo.Value[], Demo]], Assembly-CSharp";
        Assert.That(ClrTypeNames.Definition(name), Is.EqualTo("Demo.Pair`2"));
        Assert.That(ClrTypeNames.Arguments(name), Is.EqualTo(new[] { "List`1[[Game.Bot[,]]]", "Demo.Value[]" }));
        Assert.That(ClrTypeNames.Arguments("Type`2[Bot,Game.Foo]"), Is.EqualTo(new[] { "Bot", "Game.Foo" }));
        Assert.That(ClrTypeNames.Arguments("Type`1[[Bot]"), Is.Empty);
    }

    [Test]
    public void DiskFilterSkipsNonGraphsAndDecodesUtf8WithBom()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "_baseInfo: only a reference");
            Assert.That(MarkerScanner.ReadGraphFile(path), Is.Null);
            var text = new string('a', 65530) + "\n  _serializedGraph: '{\"_type\":\"Игра.Бот\"}'";
            File.WriteAllText(path, text, new System.Text.UTF8Encoding(true));
            Assert.That(MarkerScanner.ReadGraphFile(path), Is.EqualTo(text));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase("Game.Outer`1+Inner`2", "Game.Outer`1+New`2")]
    [TestCase("Game.Outer`1+Inner", "Game.Outer`1+New")]
    [TestCase("Outer`1", "New`1")]
    [TestCase("Bot", "New")]
    public void RenamingShortNamePreservesScopeAndArity(string original, string expected) =>
        Assert.That(ClrTypeNames.RenameShortName(original, "New"), Is.EqualTo(expected));
}
