using ProtoBuf;
using ProtoBuf.Meta;
using Shouldly;
using TextServices.Core.Models;

namespace TextServices.Tests.Core;

/// <summary>
/// Keeps the published schema (<c>src/TextServices.Core/Models/textservices.proto</c>) in step with
/// the protobuf-net contracts on <see cref="Text"/> and <see cref="AutoComplete"/>.
/// Non-.NET consumers read stored artefacts with that file, so a model change that alters the
/// wire format must update it too. If this test fails, check the change against the rules in
/// PROTOBUF-INTEROPERABILITY.md at the repository root (never renumber, retype or reuse a field),
/// then replace the .proto body with the generated schema printed in the failure message,
/// keeping the header comment.
/// </summary>
public class ProtoSchemaTests
{
    private static readonly string ProtoPath = Path.Combine(AppContext.BaseDirectory, "textservices.proto");

    private static string GenerateSchema() =>
        FixKnownGeneratorBugs(RuntimeTypeModel.Default.GetSchema(new SchemaGenerationOptions
        {
            Syntax = ProtoSyntax.Proto3,
            Package = "textservices",
            Types = { typeof(Text), typeof(AutoComplete) },
        }));

    /// <summary>
    /// protobuf-net 3.2's schema generator declares the AutoComplete bucket value as a message type
    /// <c>HashSet_String</c> that it never defines, so its output is not a valid .proto. On the wire the
    /// set is written as an inline <c>repeated string</c>
    /// (<see cref="AutoComplete_BucketValues_AreWrittenAsRepeatedString"/> proves it), so that is what
    /// the published schema says.
    /// </summary>
    private static string FixKnownGeneratorBugs(string schema) =>
        schema.Replace("HashSet_String Value = 2;", "repeated string Value = 2;");

    /// <summary>Drops full-line comments and blank lines, and normalises line endings.</summary>
    private static string Normalise(string schema) =>
        string.Join("\n", schema
            .Replace("\r\n", "\n")
            .Split('\n')
            .Select(l => l.TrimEnd())
            .Where(l => l.Length > 0 && !l.TrimStart().StartsWith("//")));

    [Fact]
    public void PublishedProto_MatchesProtobufNetContracts()
    {
        File.Exists(ProtoPath).ShouldBeTrue($"Expected the published schema at {ProtoPath}");

        var generated = GenerateSchema();
        var published = File.ReadAllText(ProtoPath);

        Normalise(published).ShouldBe(Normalise(generated),
            $"textservices.proto is out of step with the model contracts. Generated schema:\n\n{generated}");
    }

    // Mirror of the AutoComplete bucket entry as textservices.proto declares it:
    // string Key = 1; repeated string Value = 2;
    [ProtoContract]
    private class BucketEntryMirror
    {
        [ProtoMember(1)] public string Key { get; set; } = string.Empty;
        [ProtoMember(2)] public List<string> Value { get; set; } = [];
    }

    [ProtoContract]
    private class AutoCompleteMirror
    {
        [ProtoMember(1)] public List<BucketEntryMirror> Buckets { get; set; } = [];
    }

    [Fact]
    public void AutoComplete_BucketValues_AreWrittenAsRepeatedString()
    {
        var original = new AutoComplete
        {
            Buckets =
            {
                ["qui"] = ["quick", "quiet"],
                ["bro"] = ["brown"],
            },
        };

        using var ms = new MemoryStream();
        Serializer.Serialize(ms, original);
        ms.Position = 0;
        var mirror = Serializer.Deserialize<AutoCompleteMirror>(ms);

        mirror.Buckets.Select(b => b.Key).ShouldBe(original.Buckets.Keys, ignoreOrder: true);
        foreach (var entry in mirror.Buckets)
            entry.Value.ShouldBe(original.Buckets[entry.Key], ignoreOrder: true);
    }
}
