// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant.Tests;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using NUnit.Framework;

[State]
public partial class TrackedValues : State
{
    public StateDictionary<string, string> Labels { get; set; } = new();
    public StateList<int?> Numbers { get; set; } = new();
}

[State]
public partial class MixedCollections : State
{
    public StateDictionary<string, StringDictState> ByName { get; set; } = new();
    public StateList<StringDictState> Ordered { get; set; } = new();
    public Dictionary<string, StateList<int>> Legacy { get; set; } = new();
    public List<StateDictionary<string, string>> Rows { get; set; } = new();
}

[TestFixture]
public class TrackedCollectionTests
{
    [Test]
    public void OrdinaryCollectionsInsideTrackedNodesRemainIsolatedAcrossAliases()
    {
        var item = new StringDictState { Map = { ["owner"] = "original" } };
        var parent = new MixedCollections
        {
            ByName = { ["x"] = item },
            Ordered = { item, item },
            Legacy = { ["x"] = new() { 1, 2 } },
            Rows = { new() { ["k"] = "v" } }
        };
        parent.Freeze();
        var branch = new TrackedStateClone<MixedCollections>(parent);
        var sibling = new TrackedStateClone<MixedCollections>(parent);
        branch.Value.Ordered[1].Map["owner"] = "branch";
        branch.Value.Legacy["x"][1] = 3;
        branch.Value.Rows[0].Remove("k");
        var delta = branch.Capture();
        var copy = StateChangeSet<MixedCollections>.FromJson(delta.ToJson()).Apply(parent);
        Assert.That(copy.ByName["x"], Is.SameAs(copy.Ordered[0]));
        Assert.That(copy.Ordered[0], Is.SameAs(copy.Ordered[1]));
        Assert.That(copy.ByName["x"].Map["owner"], Is.EqualTo("branch"));
        Assert.That(copy.Legacy["x"], Is.EqualTo(new[] { 1, 3 }));
        Assert.That(copy.Rows[0], Is.Empty);
        Assert.That(sibling.Capture().Count, Is.Zero);
        Assert.That(sibling.Value.Ordered[0].Map["owner"], Is.EqualTo("original"));
        parent.ValidateNotMutated();
    }

    [Test]
    public void RandomMixedGraphEditsRetainAliasTopologyAcrossReplay()
    {
        var random = new Random(271828);
        var parent = new MixedCollections();
        var replay = new MixedCollections();
        for (int step = 0; step < 512; step++)
        {
            var branch = new TrackedStateClone<MixedCollections>(parent);
            var child = branch.Value;
            for (int i = 0; i < 5; i++)
            {
                string key = random.Next(6).ToString();
                if (!child.ByName.TryGetValue(key, out var node))
                {
                    child.ByName[key] = node = new StringDictState();
                }

                int index = random.Next(child.Ordered.Count + 1);
                switch (random.Next(9))
                {
                    case 0: child.Ordered.Insert(index, node); break;
                    case 1 when index < child.Ordered.Count: child.Ordered.RemoveAt(index); break;
                    case 2 when index < child.Ordered.Count: child.ByName[key] = child.Ordered[index]; break;
                    case 3: child.ByName.Remove(key); break;
                    case 4: child.ByName[key] = (StringDictState)node.Clone(); break;
                    case 5 when index < child.Ordered.Count: child.Ordered[index].Map.Remove(key); break;
                    case 6: child.Legacy[key] = new() { step, i }; break;
                    case 7 when child.Legacy.ContainsKey(key): child.Legacy[key][0] = i; break;
                    default: node.Map[key] = step.ToString(); break;
                }
            }

            var delta = branch.Capture();
            replay = StateChangeSet<MixedCollections>.FromJson(delta.ToJson()).Apply(replay);
            Assert.That(replay.StringRepresentation(), Is.EqualTo(child.StringRepresentation()), $"step {step}");
            foreach (var pair in child.ByName)
            {
                for (int i = 0; i < child.Ordered.Count; i++)
                {
                    Assert.That(ReferenceEquals(replay.ByName[pair.Key], replay.Ordered[i]),
                        Is.EqualTo(ReferenceEquals(pair.Value, child.Ordered[i])), $"step {step}, key {pair.Key}, index {i}");
                }
            }

            parent = child;
        }
    }

    [Test]
    public void ChangedBaseAndReplacedCollectionsCannotReuseStaleJournals()
    {
        var parent = new TrackedValues { Labels = { ["a"] = "old" }, Numbers = { 1 } };
        var child = (TrackedValues)parent.Clone();
        parent.Labels["a"] = "new";
        parent.Numbers[0] = 2;
        AssertReplay(parent, child);
        var other = new TrackedValues { Labels = { ["b"] = null }, Numbers = { 3 } };
        var unrelatedClone = (TrackedValues)other.Clone();
        child.Labels = unrelatedClone.Labels;
        child.Numbers = unrelatedClone.Numbers;
        AssertReplay(parent, child);
        AssertReplay(new TrackedValues { Labels = null, Numbers = null }, child);
        AssertReplay(child, new TrackedValues { Labels = null, Numbers = null });
    }

    [Test]
    public void RevertedAndFailedWritesHaveNoNetEffect()
    {
        var parent = new TrackedValues { Labels = { ["a"] = "old" }, Numbers = { 1 } };
        var branch = new TrackedStateClone<TrackedValues>(parent);
        var values = branch.Value;
        Assert.Throws<ArgumentException>(() => values.Labels.Add("a", "duplicate"));
        Assert.Throws<ArgumentOutOfRangeException>(() => values.Numbers[1] = 5);
        values.Labels.Add("b", "temporary");
        values.Labels.Remove("b");
        values.Labels["a"] = null;
        values.Labels["a"] = "old";
        values.Numbers[0] = null;
        values.Numbers[0] = 1;
        Assert.That(branch.Capture().Count, Is.Zero);
        values.Labels["a"] = "after";
        values.Numbers[0] = 42;
        Assert.That(branch.Capture().Count, Is.EqualTo(2));
        AssertReplay(parent, values);
    }

    [Test]
    public void LiveViewsDoNotExposeUntrackedBackingStorage()
    {
        var parent = new TrackedValues { Numbers = { 1 } };
        var child = (TrackedValues)parent.Clone();
        var keys = ((IDictionary)child.Labels).Keys;
        var values = ((IDictionary)child.Labels).Values;
        ((IDictionary)keys.SyncRoot)["key"] = "one";
        ((IDictionary)values.SyncRoot)["other"] = "two";
        ((IList)((ICollection)child.Numbers).SyncRoot)[0] = 5;
        Assert.That(keys, Is.EquivalentTo(new[] { "key", "other" }));
        Assert.That(values, Is.EquivalentTo(new[] { "one", "two" }));
        AssertReplay(parent, child);
    }

    [Test]
    public void ConcurrentSiblingBranchesCanShareAFrozenParent()
    {
        var parent = new TrackedValues { Numbers = { 1 }, Labels = { ["x"] = "parent" } };
        parent.Freeze();
        System.Threading.Tasks.Parallel.For(0, 128, i =>
        {
            var branch = new TrackedStateClone<TrackedValues>(parent);
            branch.Value.Numbers[0] = i;
            branch.Value.Labels["x"] = i.ToString();
            var copy = branch.Capture().Apply(parent);
            Assert.That(copy.Numbers[0], Is.EqualTo(i));
            Assert.That(copy.Labels["x"], Is.EqualTo(i.ToString()));
        });
        parent.ValidateNotMutated();
    }

    [Test]
    public void ExhaustiveShortListHistoriesAgreeWithStructuralDiff()
    {
        for (int code = 0; code < 4096; code++)
        {
            var parent = new TrackedValues { Numbers = { null, 1, 1 } };
            var branch = new TrackedStateClone<TrackedValues>(parent);
            var actual = branch.Value.Numbers;
            var expected = new List<int?>(parent.Numbers);
            for (int shift = 0; shift < 12; shift += 3)
            {
                void Apply(IList<int?> list)
                {
                    switch ((code >> shift) & 7)
                    {
                        case 0: list.Insert(0, null); break;
                        case 1: list.Add(1); break;
                        case 2: list.Clear(); break;
                        case 3 when list.Count > 0: list.RemoveAt(0); break;
                        case 4 when list.Count > 0: list[list.Count - 1] = null; break;
                        case 5 when list.Count > 0: list[0] = 2; break;
                        case 6: list.Remove(1); break;
                        case 7: list.Insert(list.Count / 2, 2); break;
                    }
                }

                Apply(actual);
                Apply(expected);
            }

            var detached = new TrackedValues { Numbers = new(expected) };
            var delta = branch.Capture();
            Assert.That(delta.ToJson(), Is.EqualTo(StateChangeSet<TrackedValues>.Capture(parent, detached).ToJson()), $"history {code}");
            Assert.That(delta.Apply(parent).Numbers, Is.EqualTo(expected), $"history {code}");
        }
    }

    [Test]
    public void RewriteThenAppendIsEquivalentToInsertingBeforeTheSurvivor()
    {
        var parent = new TrackedValues { Numbers = { 1, 2 } };
        var branch = new TrackedStateClone<TrackedValues>(parent);
        branch.Value.Numbers[1] = 3;
        branch.Value.Numbers.Add(2);
        var other = new TrackedStateClone<TrackedValues>(parent);
        other.Value.Numbers.Insert(1, 3);
        Assert.That(branch.Capture().ToJson(), Is.EqualTo(other.Capture().ToJson()));
        AssertReplay(parent, branch.Value);
    }

    [Test]
    public void ClonePreservesComparerEvenWhenDeltaCannotRepresentIt()
    {
        var parent = new TrackedValues { Labels = new(StringComparer.OrdinalIgnoreCase) { ["KEY"] = "a" } };
        var child = (TrackedValues)parent.Clone();
        child.Labels["key"] = "b";
        Assert.That(child.Labels.Count, Is.EqualTo(1));
        Assert.That(child.Labels["KEY"], Is.EqualTo("b"));
        Assert.That(parent.Labels["key"], Is.EqualTo("a"));
        Assert.Throws<NotSupportedException>(() => StateChangeSet<TrackedValues>.Capture(parent, child));
    }

    private static IEnumerable<int> Seeds => Enumerable.Range(0, 32).Select(i => 971 + i * 7919);

    [Test, Explicit("Extended deterministic fuzz sweep for collection changes")]
    public void ExtendedCollectionFuzz()
    {
        for (int seed = 0; seed < 512; seed++)
        {
            FuzzBranchesAgainstOrdinaryCollectionsAndUntrackedDiff(seed);
        }
    }

    [TestCaseSource(nameof(Seeds))]
    public void FuzzBranchesAgainstOrdinaryCollectionsAndUntrackedDiff(int seed)
    {
        var random = new Random(seed);
        var parent = new TrackedValues { Numbers = { 0, null, 2 }, Labels = { [""] = null } };
        for (int step = 0; step < 64; step++)
        {
            var labels = new Dictionary<string, string>(parent.Labels);
            var numbers = new List<int?>(parent.Numbers);
            var branch = new TrackedStateClone<TrackedValues>(parent);
            var sibling = (TrackedValues)parent.Clone();
            var child = branch.Value;
            int count = random.Next(1, 13);
            for (int i = 0; i < count; i++)
            {
                int op = random.Next(20);
                int n = random.Next(32);
                string key = n switch { 0 => "", 1 => "a.b/[0]", 2 => "$id", _ => (n % 8).ToString() };
                string value = random.Next(4) == 0 ? null : random.Next().ToString();
                Mutate(labels, numbers, op, n, key, value);
                Mutate(child.Labels, child.Numbers, op, n, key, value);
            }

            string position = $"seed {seed}, transition {step}";
            Assert.That(child.Labels, Is.EquivalentTo(labels), position);
            Assert.That(child.Numbers, Is.EqualTo(numbers), position);
            Assert.That(parent.StringRepresentation(true), Is.EqualTo(sibling.StringRepresentation(true)), position);
            var delta = branch.Capture();
            var replay = StateChangeSet<TrackedValues>.FromJson(delta.ToJson()).Apply(parent);
            Assert.That(replay.Labels, Is.EquivalentTo(labels), position);
            Assert.That(replay.Numbers, Is.EqualTo(numbers), position);

            // JSON round-trip deliberately breaks clone lineage, forcing a full comparison.
            var detached = JsonSerializer.Deserialize<TrackedValues>(JsonSerializer.Serialize(child));
            AssertReplay(parent, detached);
            Assert.That(delta.ToJson(), Is.EqualTo(StateChangeSet<TrackedValues>.Capture(parent, detached).ToJson()), position);
            Assert.That(branch.Capture().ToJson(), Is.EqualTo(delta.ToJson()), position);
            parent = step % 2 == 0 ? replay : child;
        }
    }

    private static void Mutate(IDictionary<string, string> labels, IList<int?> numbers, int op, int n,
        string key, string value)
    {
        int? number = value == null ? null : n;
        int index = numbers.Count == 0 ? 0 : n % numbers.Count;
        switch (op)
        {
            case 0: labels.Remove(key); break;
            case 1: ((IDictionary)labels).Remove(key); break;
            case 2: ((IDictionary)labels)[key] = value; break;
            case 3: labels.Remove(new KeyValuePair<string, string>(key, value)); break;
            case 4 when !labels.ContainsKey(key): labels.Add(key, value); break;
            case 5 when !labels.ContainsKey(key): ((IDictionary)labels).Add(key, value); break;
            case 6 when !labels.ContainsKey(key): labels.Add(new KeyValuePair<string, string>(key, value)); break;
            case 7 when n < 8: labels.Clear(); break;
            case 8: numbers.Insert(n % (numbers.Count + 1), number); break;
            case 9: numbers.Add(number); break;
            case 10 when numbers.Count > 0: numbers.RemoveAt(index); break;
            case 11: numbers.Remove(number); break;
            case 12 when n < 8: numbers.Clear(); break;
            case 13 when numbers.Count > 0: ((IList)numbers)[index] = number; break;
            case 14 when numbers.Count > 0: numbers[index] = number; break;
            case 15: ((IList)numbers).Insert(index, number); break;
            default: labels[key] = value; break;
        }
    }

    private static void AssertReplay(TrackedValues parent, TrackedValues child)
    {
        var delta = StateChangeSet<TrackedValues>.Capture(parent, child);
        var replay = StateChangeSet<TrackedValues>.FromJson(delta.ToJson()).Apply(parent);
        Assert.That(replay.StringRepresentation(), Is.EqualTo(child.StringRepresentation()));
    }
}
