// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant.Tests;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using NUnit.Framework;

[State]
public partial class ChangeRoot : State
{
    public Dictionary<string, List<ChangeNode>> Groups { get; set; } = new();
    public ChangeNode Selected { get; set; }
    public DateTime? Time { get; set; }
}

[State]
[JsonDerivedType(typeof(DerivedChangeNode), "derived")]
public partial class ChangeNode : State
{
    public ChangeNode Next { get; set; }
    public string Name { get; set; }
}

[State]
public partial class DerivedChangeNode : ChangeNode
{
    public long Number { get; set; }
}

[State]
public partial class SharedBytesState : State
{
    [SharedState(Fingerprint = nameof(Fingerprint))]
    public List<byte> Data { get; set; } = new();
    private string Fingerprint => Convert.ToBase64String(Data.ToArray());
    public int Counter { get; set; }
}

[TestFixture]
public class StateChangeSetTests
{
    private static T Replay<T>(T parent, T child) where T : State
    {
        var delta = StateChangeSet<T>.Capture(parent, child);
        var copy = StateChangeSet<T>.FromJson(delta.ToJson()).Apply(parent);
        Assert.That(copy.StringRepresentation(), Is.EqualTo(child.StringRepresentation()));
        Assert.That(copy.IsFrozen, Is.False);
        Assert.That(copy, Is.Not.SameAs(parent));
        return copy;
    }

    [Test]
    public void OnlyExplicitMigrationCanRebindOldHashesAndPreserveAddedDefaults()
    {
        var original = new ChangeRoot();
        var successor = new ChangeRoot { Selected = new ChangeNode { Name = "saved" } };
        var old = StateChangeSet<ChangeRoot>.Capture(original, successor);
        var upgraded = new ChangeRoot { Time = DateTime.UnixEpoch };
        Assert.Throws<InvalidOperationException>(() => old.Apply(upgraded));
        var rebound = old.RebaseForSchemaMigration(upgraded);
        var result = StateChangeSet<ChangeRoot>.FromJson(rebound.ToJson()).Apply(upgraded);
        Assert.That(result.Time, Is.EqualTo(upgraded.Time));
        Assert.That(result.Selected.Name, Is.EqualTo("saved"));
        Assert.That(upgraded.Selected, Is.Null);
        Assert.Throws<InvalidOperationException>(() => rebound.Apply(original));
    }

    [Test]
    public void BranchesRemainIndependentAfterCapture()
    {
        var parent = new NestedDictState();
        parent.Map["key"] = new StringValueState { Value = "original" };
        parent.Freeze();
        var left = (NestedDictState)parent.Clone();
        var right = (NestedDictState)parent.Clone();
        left.Map["key"].Value = "left";
        right.Map["key"].Value = "right";
        var delta = StateChangeSet<NestedDictState>.Capture(parent, left);
        left.Map.Clear();
        var result = delta.Apply(parent);
        result.Map["key"].Value = "changed again";
        Assert.That(delta.Apply(parent).Map["key"].Value, Is.EqualTo("left"));
        Assert.That(Replay(parent, right).Map["key"].Value, Is.EqualTo("right"));
        Assert.That(parent.Map["key"].Value, Is.EqualTo("original"));
        Assert.Throws<InvalidOperationException>(() => delta.Apply(right));
    }

    [Test]
    public void PreservesCyclesSplitsAliasesAndLinksNewDerivedNodes()
    {
        var node = new ChangeNode { Name = "old" };
        node.Next = node;
        var parent = new ChangeRoot { Selected = node };
        parent.Groups["a.b/0"] = new() { node, node };
        var child = (ChangeRoot)parent.Clone();
        Assert.That(StateChangeSet<ChangeRoot>.Capture(parent, child).Count, Is.Zero);
        var other = new DerivedChangeNode { Number = long.MaxValue, Next = child.Selected };
        child.Groups["a.b/0"][1] = other;
        child.Selected.Next = other;
        child.Selected = other;
        var copy = Replay(parent, child);
        Assert.That(copy.Selected, Is.SameAs(copy.Groups["a.b/0"][1]));
        Assert.That(copy.Selected.Next.Next, Is.SameAs(copy.Selected));
        Assert.That(((DerivedChangeNode)copy.Selected).Number, Is.EqualTo(long.MaxValue));
        Assert.That(parent.Selected.Next, Is.SameAs(parent.Selected));

        var split = (ChangeRoot)parent.Clone();
        split.Selected = new ChangeNode { Name = "independent" };
        Assert.That(Replay(parent, split).Selected, Is.Not.SameAs(parent.Selected));
    }

    [Test]
    public void DistinguishesMissingNullAndEmptyAndPreservesDateTimeKind()
    {
        var parent = new ChangeRoot { Time = new DateTime(123, DateTimeKind.Unspecified) };
        parent.Groups[""] = null;
        parent.Groups["remove"] = new();
        var child = new ChangeRoot { Time = new DateTime(123, DateTimeKind.Utc) };
        child.Groups[""] = new() { null };
        child.Groups["$id"] = null;
        Assert.That(Replay(parent, child).Time.Value.Kind, Is.EqualTo(DateTimeKind.Utc));
        Replay(child, parent);
        Replay(child, new ChangeRoot { Groups = null });
    }

    [Test]
    public void SparseEditsDoNotCarryUnchangedPayloads()
    {
        var parent = new StringListState { Items = { new string('x', 100000), "tail" } };
        var child = (StringListState)parent.Clone();
        child.Items.Insert(0, "head");
        var delta = StateChangeSet<StringListState>.Capture(parent, child);
        Assert.That(delta.ToJson().Length, Is.LessThan(500));
        Replay(parent, child);
        Replay(child, parent);
        child.Items.RemoveAt(0);
        Assert.That(StateChangeSet<StringListState>.Capture(parent, child).Count, Is.Zero);
    }

    [Test]
    public void TrackedCloneAlignsEditedSurvivorsAcrossQueueOperations()
    {
        var parent = new NestedListState();
        for (int i = 0; i < 100; i++)
        {
            parent.Items.Add(new StringValueState { Value = $"message {i}" });
        }

        parent.Freeze();
        var branch = new TrackedStateClone<NestedListState>(parent);
        branch.Value.Items.RemoveAt(0);
        branch.Value.Items[75].Value = "updated";
        var dequeue = branch.Capture();
        Assert.That(dequeue.Count, Is.EqualTo(2));
        Assert.That(StateChangeSet<NestedListState>.FromJson(dequeue.ToJson()).Apply(parent).StringRepresentation(),
            Is.EqualTo(branch.Value.StringRepresentation()));
        branch.Value.Items.Insert(0, new StringValueState { Value = "replacement" });
        branch.Value.Items.Insert(1, branch.Value.Items[0]);
        var copy = branch.Capture().Apply(parent);
        Assert.That(copy.Items[0], Is.SameAs(copy.Items[1]));
        Assert.That(copy.Items[77].Value, Is.EqualTo("updated"));
        Assert.That(dequeue.Apply(parent).Items[0].Value, Is.EqualTo("message 1"));
    }

    [Test]
    public void StringMapsAreDeterministicAndRejectIncompatibleComparers()
    {
        var parent = new StringDictState { Map = { ["remove"] = null, ["update"] = "value" } };
        var child = new StringDictState { Map = { ["update"] = null, ["a/b"] = null, [""] = "added" } };
        var reordered = new StringDictState { Map = { [""] = "added", ["a/b"] = null, ["update"] = null } };
        Assert.That(StateChangeSet<StringDictState>.Capture(parent, child).ToJson(),
            Is.EqualTo(StateChangeSet<StringDictState>.Capture(parent, reordered).ToJson()));
        Assert.That(Replay(parent, child).Map, Is.EquivalentTo(child.Map));
        child.Map = new(StringComparer.OrdinalIgnoreCase);
        Assert.Throws<NotSupportedException>(() => StateChangeSet<StringDictState>.Capture(parent, child));
    }

    [Test]
    public void SharedBytesAreReplacedWithoutMutatingTheParent()
    {
        var parent = new SharedBytesState { Data = { 1, 2 } };
        var child = (SharedBytesState)parent.Clone();
        child.Counter++;
        Assert.That(Replay(parent, child).Data, Is.SameAs(parent.Data));
        child.Counter = parent.Counter;
        child.Data = new() { 3, 4 };
        Assert.That(Replay(parent, child).Data, Is.Not.SameAs(child.Data));
        var json = JsonNode.Parse(StateChangeSet<SharedBytesState>.Capture(parent, child).ToJson());
        Assert.That(json["Edits"][0]["Value"].GetValue<string>(), Is.EqualTo("AwQ="));
        json["Edits"][0]["Value"] = new JsonArray(3, 4);
        Assert.That(StateChangeSet<SharedBytesState>.FromJson(json.ToJsonString()).Apply(parent).Data, Is.EqualTo(child.Data));
        json["Edits"][0]["Path"] = new JsonArray("Data", "0");
        Assert.Throws<JsonException>(() => StateChangeSet<SharedBytesState>.FromJson(json.ToJsonString()).Apply(parent));
        Assert.That(parent.Data, Is.EqualTo(new byte[] { 1, 2 }));
    }

    [Test]
    public void RejectsIncompatibleAndIncompleteDocuments()
    {
        var parent = new IntValueState();
        var delta = StateChangeSet<IntValueState>.Capture(parent, new IntValueState { Value = 42 });
        Assert.Throws<JsonException>(() => StateChangeSet<StringValueState>.FromJson(delta.ToJson()));
        var json = JsonNode.Parse(delta.ToJson());
        json["Edits"] = new JsonArray();
        Assert.Throws<InvalidOperationException>(() => StateChangeSet<IntValueState>.FromJson(json.ToJsonString()).Apply(parent));
        json["Version"] = 2;
        Assert.Throws<JsonException>(() => StateChangeSet<IntValueState>.FromJson(json.ToJsonString()));
        Assert.That(parent.Value, Is.Zero);
    }

    [Test]
    public void RandomEditsReplayAsAChain()
    {
        var random = new Random(451);
        var parent = new ChangeRoot();
        var replay = new ChangeRoot();
        for (int step = 0; step < 300; step++)
        {
            var branch = new TrackedStateClone<ChangeRoot>(parent);
            var child = branch.Value;
            string key = random.Next(6).ToString();
            if (!child.Groups.TryGetValue(key, out var items))
            {
                child.Groups[key] = items = new();
            }

            if (items.Count == 0 || random.Next(3) == 0)
            {
                items.Insert(random.Next(items.Count + 1), new ChangeNode { Name = step.ToString() });
            }
            else
            {
                int index = random.Next(items.Count);
                switch (random.Next(5))
                {
                    case 0: items.RemoveAt(index); break;
                    case 1: items[index].Name = null; break;
                    case 2: child.Groups.Remove(key); break;
                    case 3: child.Selected = items[index]; break;
                    case 4: items[index].Next = child.Selected; break;
                }
            }

            var delta = branch.Capture();
            replay = StateChangeSet<ChangeRoot>.FromJson(delta.ToJson()).Apply(replay);
            Assert.That(replay.StringRepresentation(), Is.EqualTo(child.StringRepresentation()), $"Step {step}");
            parent = child;
        }
    }
}
