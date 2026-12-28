using System;
using System.Collections.Generic;
using System.Linq;
using NodeCanvasUsages.Core.Json;
using NodeCanvasUsages.Core.Model;
using NodeCanvasUsages.Core.Yaml;
using NUnit.Framework;

namespace NodeCanvasUsages.Core.Tests;

[TestFixture]
public class GraphIntegrityTests
{
    private const string Call = """{"method":{"_baseInfo":"Game.Bot|Run|System.Void","_paramsInfo":""}}""";
    private static string Asset(string json) => "  _serializedGraph: '" + json.Replace("'", "''") + "'\n";

    [TestCase("'unfinished")]
    [TestCase("\"unfinished")]
    [TestCase("\"bad\\q\"")]
    [TestCase("\"\\Uffffffff\"")]
    [TestCase("'{bad}'")]
    public void InvalidSlotCannotConsumeNextDocument(string malformed)
    {
        var text = "--- !u!114 &1\n  _serializedGraph: " + malformed + "\n--- !u!114 &2\n" + Asset(Call);
        var errors = new List<Exception>();
        var usages = GraphScanner.Scan(text, "scene.unity", errors.Add);
        Assert.That(errors, Has.Count.EqualTo(1));
        Assert.That(errors[0].Message, Does.Contain("scene.unity"));
        Assert.That(usages.Single().MemberName, Is.EqualTo("Run"));
        Assert.That(usages[0].Offset, Is.EqualTo(text.IndexOf("\"Game.Bot", StringComparison.Ordinal)));
    }

    [Test]
    public void RenamingPreservesCommentAndMixedLineEndings()
    {
        var text = "--- !u!114 &1\r\nMonoBehaviour:\n" + Asset(Call).TrimEnd() + "  # keep\r\n  other: value\n";
        var result = GraphRewriter.RewriteTypes(text, GraphRewriter.RenameType("Game.Bot", "Game.Npc"));
        Assert.That(result, Is.EqualTo(text.Replace("Game.Bot", "Game.Npc")));
    }

    [TestCase(ScalarStyle.DoubleQuoted)]
    [TestCase(ScalarStyle.Plain)]
    [TestCase(ScalarStyle.SingleQuoted)]
    public void RepeatedReferencesHaveDistinctSourceOffsets(ScalarStyle style)
    {
        var json = "{\"nodes\":[" + Call + "," + Call + "]}";
        var text = style switch
        {
            ScalarStyle.DoubleQuoted => YamlScalar.EncodeDouble("_serializedGraph", 2, json).Single(),
            ScalarStyle.Plain => "  _serializedGraph: " + json,
            _ => Asset(json)
        };
        var offsets = GraphScanner.Scan(text, "a.asset").Select(u => u.Offset).ToArray();
        Assert.That(offsets, Has.Length.EqualTo(2));
        Assert.That(offsets, Is.Ordered.Ascending.And.Unique);
        foreach (var offset in offsets)
            Assert.That(text.Substring(offset).TrimStart('\\'), Does.StartWith("\"Game.Bot"));
    }

    [Test]
    public void NestedRecoveryReferencesHaveIndependentLocationsAndEdits()
    {
        static string Wrap(string json) => "{\"_missingType\":\"Game.Lost\",\"_recoveryState\":" + FsJson.Quote(json) + "}";
        var json = Wrap(Wrap("[" + Call + "," + Call + "]"));
        var text = Asset(json);
        var usages = GraphScanner.Scan(text, "a.asset");
        Assert.That(usages, Has.Count.EqualTo(2));
        Assert.That(usages.Distinct().Count(), Is.EqualTo(2));
        foreach (var usage in usages)
        {
            Assert.That(usage.MissingType, Is.EqualTo("Game.Lost"));
            Assert.That(text.Substring(usage.Offset).TrimStart('\\'), Does.StartWith("\"Game.Bot"));
        }
        Assert.That(GraphRewriter.RenameReferences(json, _ => true, "Go"), Is.EqualTo(json.Replace("Run", "Go")));
    }

    [Test]
    public void ScannerAndRenameAgreeOnFieldIdentity()
    {
        const string json = """
            {"field":{"_baseInfo":"Game.Bot|get_status|System.String"},"method":{"_baseInfo":"Game.Bot|Run","_paramsInfo":""}}
            """;
        var usages = GraphScanner.Scan(Asset(json), "a.asset");
        Assert.That(usages.Select(u => u.PlainMemberName), Is.EqualTo(new[] { "get_status", "Run" }));
        Assert.That(usages[0].IsPropertyAccessor, Is.False);
        Assert.That(GraphRewriter.RenameReferences(json, r => r.IsField, "status"),
            Is.EqualTo(json.Replace("get_status", "status")));
    }

    [Test]
    public void AssemblyNamesAndGenericMethodArguments()
    {
        const string json = """
            {"_type":"Игра.Бот,Игра.Core","_genericArgumentsInfo":"Игра.Цель|List`1[[Игра.Бот, Игра.Core]]","_paramsInfo":"Игра.Бот[,]|Игра.Бот&, Игра.Core"}
            """;
        Assert.That(GraphScanner.ScanTypeNames(Asset(json), "a.asset"),
            Is.EquivalentTo(new[] { "Игра.Бот", "Игра.Цель", "List`1" }));
        Assert.That(GraphRewriter.RewriteTypeNames(json, GraphRewriter.RenameNamespace("Игра", "Game")),
            Is.EqualTo(json.Replace("Игра.Бот", "Game.Бот").Replace("Игра.Цель", "Game.Цель")));
    }

    [Test]
    public void ConnectionRefIsAnIdNotAnArrayIndex()
    {
        const string json = """
            {"connections":[{"_sourceNode":{"$ref":"42"},"_targetNode":{"$ref":"10"},"$type":"Transition","_condition":
            """ + Call + """
            }],"nodes":[{"$id":"10","$type":"Idle"},{"$id":"42","$type":"Fight"}]}
            """;
        var usage = GraphScanner.Scan(Asset(json), "a.asset").Single();
        Assert.That(usage.NodeIndex, Is.EqualTo(1));
        Assert.That(usage.OwnerLabel, Is.EqualTo("#1->#0"));
        Assert.That(usage.NodeTitle, Is.EqualTo("Transition from Fight"));
    }

    [Test]
    public void PathologicalDepthIsAFormatError()
    {
        var nested = new string('[', 500) + "0" + new string(']', 500);
        Assert.That(() => FsJson.Parse(nested), Throws.TypeOf<FormatException>());
    }

    [Test]
    public void BatchMatchesOriginalSignaturesAndEditsEachScalarOnce()
    {
        const string json = """
            {"nodes":[{"_baseInfo":"Bot|A|Bot","_paramsInfo":"Bot"},{"_baseInfo":"Bot|B|Bot","_paramsInfo":"Bot"},{"_baseInfo":"Bot|A|Bot","_paramsInfo":"Bot","_genericArgumentsInfo":"Bot"}],"text":"Bot|A|Bot"}
            """;
        var text = Asset(json);
        var usages = GraphScanner.ScanFile(text, "x.asset").Usages;
        var changes = new[]
        {
            GraphRename.Type("Bot", "Npc"),
            GraphRename.Members(new[] { usages[0] }, "B"),
            GraphRename.Members(new[] { usages[1] }, "C")
        };
        foreach (var batch in new[] { changes, Enumerable.Reverse(changes).ToArray() })
        {
            var edits = GraphRewriter.ComputeJsonEdits(text, GraphRename.Combine(batch));
            Assert.That(edits, Has.Count.EqualTo(1));
            var updated = GraphRewriter.Apply(text, edits);
            Assert.That(updated, Does.Contain("\"text\":\"Bot|A|Bot\""));
            var result = GraphScanner.ScanFile(updated, "x.asset");
            Assert.That(result.Usages.Select(u => u.MemberName), Is.EqualTo(new[] { "B", "C", "A" }));
            Assert.That(result.TypeNames, Is.EqualTo(new[] { "Npc" }));
            Assert.That(result.Usages.Last().GenericArgumentsInfo, Is.EqualTo("Npc"));
        }
    }

    [Test]
    public void BatchKeepsMalformedSlotsAndEditsValidSiblings()
    {
        const string bad = "--- !u!114 &1\n  _serializedGraph: '{bad}'\n--- !u!114 &2\n  _serializedGraph: \"bad\\q\"\n";
        var text = bad + "--- !u!114 &3\n" + Asset(Call);
        var errors = new List<FormatException>();
        var rewrite = GraphRename.Combine(new[] { GraphRename.Type("Game", "Demo", isNamespace: true) });
        var edits = GraphRewriter.ComputeJsonEdits(text, rewrite, onError: errors.Add);
        Assert.That(errors, Has.Count.EqualTo(2));
        Assert.That(edits, Has.Count.EqualTo(1));
        Assert.That(GraphRewriter.Apply(text, edits), Is.EqualTo(text.Replace("Game.Bot", "Demo.Bot")));
    }

    [Test]
    public void SlotWithBadRecoveryKeepsSiblingEdits()
    {
        const string json = """{"_recoveryState":"{bad","_type":"Game.Bot","other":{"_baseInfo":"Game.Bot|Run|System.Void"}}""";
        var rename = GraphRename.Combine(new[] { GraphRename.Type("Game.Bot", "New.Bot") });
        Assert.That(rename(json), Is.EqualTo(json.Replace("Game.Bot", "New.Bot")));
        Assert.That(rename("""{"_type":"Game.Botany","_name":"Game.Bot"}"""), Is.Null);
    }

    [Test]
    public void QuotedEmptySlotsAreNotGraphFiles()
    {
        var text = "  _serializedGraph: ''\n  _boundGraphSerialization: \"\"\n";
        Assert.That(GraphScanner.ScanFile(text, "empty.asset").IsGraphFile, Is.False);
        Assert.That(GraphScanner.ScanFile("  other: _serializedGraph", "empty.asset").IsGraphFile, Is.False);
    }

    [Test]
    public void BindingRenamesOnlyItsMemberAndDeclaringType()
    {
        const string json = """
            {"_propertyPath":"Game.Bot.get_score","_name":"Game.Bot.get_score","method":{"_baseInfo":"Game.Bot|get_score|System.Single","_paramsInfo":""},"other":{"_propertyPath":"NPC.get_score"}}
            """;
        var usages = GraphScanner.ScanFile(Asset(json), "x.asset").Usages;
        Assert.That(usages.Select(u => u.PlainMemberName), Is.EqualTo(new[] { "get_score", "score", "get_score" }));
        Assert.That(usages[0].Kind, Is.EqualTo(UsageKind.Binding));
        var batch = GraphRename.Combine(new[]
        {
            GraphRename.Type("Game.Bot", "Game.Unit"),
            GraphRename.Members(new[] { usages[0] }, "health")
        });
        Assert.That(batch(json), Is.EqualTo(json.Replace("\"_propertyPath\":\"Game.Bot.get_score\"",
            "\"_propertyPath\":\"Game.Unit.health\"").Replace("Game.Bot|", "Game.Unit|")));
    }

    [Test]
    public void NestedAndOuterChangesUseOriginalBoundaries()
    {
        const string json = """{"_type":"Game.Bot+Sensor","_missingType":"Game.Bot+Sensor+Probe"}""";
        var batch = new GraphRename[]
        {
            GraphRename.Type("Game", "Demo", isNamespace: true),
            GraphRename.Type("Game.Bot", "Game.Unit"),
            GraphRename.Type("Game.Bot+Sensor", "Game.Bot+Radar"),
            GraphRename.Type("Game.Unit", "Game.Other")
        };
        var expected = json.Replace("Game.Bot+Sensor", "Demo.Unit+Radar");
        Assert.That(GraphRename.Combine(batch)(json), Is.EqualTo(expected));
        Assert.That(GraphRename.Combine(Enumerable.Reverse(batch))(json), Is.EqualTo(expected));
    }

    [TestCase("bogus")]
    [TestCase("1.2.3")]
    [TestCase("01")]
    [TestCase("1e")]
    [TestCase("\"\\u 123\"")]
    public void BadLiteralsCannotTriggerPartialRenames(string malformed)
    {
        var text = Asset("{\"_type\":\"Game.Bot\",\"value\":" + malformed + "}");
        var errors = new List<Exception>();
        var data = GraphScanner.ScanFile(text, "x.asset", errors.Add);
        Assert.That(errors, Has.Count.EqualTo(1));
        Assert.That(data.TypeNames, Is.Empty);
        var rewrite = GraphRename.Combine(new[] { GraphRename.Type("Game.Bot", "Demo.Unit") });
        Assert.That(GraphRewriter.ComputeJsonEdits(text, rewrite, onError: errors.Add), Is.Empty);
        Assert.That(errors, Has.Count.EqualTo(2));
    }

    [Test]
    public void AcceptsSpecialFloatLiteralsAndPreservesFormatting()
    {
        const string json = """{"_type":"Bot","x":[1.20e+04,-0.1,null,true,false,NaN,-Infinity,Infinity]}""";
        var change = GraphRename.Combine(new[] { GraphRename.Type("Bot", "Unit") });
        Assert.That(change(json), Is.EqualTo(json.Replace("Bot", "Unit")));
    }

    [Test]
    public void QuotedOwnerNamesAreDecodedBeforeDisambiguation()
    {
        var text = "\uFEFF--- !u!1 &1\nGameObject:\n  m_Name: \"\\u0411ot\"\n" +
                   "--- !u!1 &2\nGameObject:\n  m_Name: 'Бot'\n" +
                   "--- !u!114 &3\n  m_GameObject: {fileID: 1}\n  _boundGraphSerialization: '" + Call + "'\n" +
                   "--- !u!114 &4\n  m_GameObject: {fileID: 2}\n  _boundGraphSerialization: '" + Call + "'\n";
        var data = GraphScanner.ScanFile(text, "scene.unity");
        Assert.That(data.Usages.Select(u => u.BoundOwner), Is.EqualTo(new[] { "Бot#3", "Бot#4" }));
    }

    [Test]
    public void EscapesAndFoldingMapToActualReferencePositions()
    {
        var text = "  _serializedGraph: \"{\\\"_name\\\":\\\"\\U0001F600\\\",\\\r\n" +
                   "    \\\"nodes\\\": [\r\n    " + Call.Replace("\"", "\\\"") + "]}\"\r\n";
        var usage = GraphScanner.Scan(text, "x.asset").Single();
        Assert.That(usage.Offset, Is.EqualTo(text.IndexOf("\\\"Game.Bot", StringComparison.Ordinal)));
    }
}
