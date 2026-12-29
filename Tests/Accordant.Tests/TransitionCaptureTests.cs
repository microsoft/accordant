// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant.Tests;

using System;
using NUnit.Framework;

[TestFixture]
public class TransitionCaptureTests
{
    [Test]
    public void NoOpRetainsParentWithoutEncodingDiscardedCandidate()
    {
        var parent = new TrackedTable<EncodingProbe>();
        parent.Entities["a"] = new EncodingProbe();
        parent.Freeze();
        var hash = parent.GetStateHash();
        var branch = new TrackedStateClone<TrackedTable<EncodingProbe>>(parent);
        branch.Value.Entities["a"].Value = "temporary";
        branch.Value.Entities["a"].Value = null;
        EncodingProbe.Reads = 0;
        var delta = branch.CaptureForTransition();
        Assert.That(EncodingProbe.Reads, Is.EqualTo(2));
        Assert.That(delta.Count, Is.Zero);
        Assert.That(branch.Value.IsFrozen, Is.False);
        Assert.That(delta.Apply(parent).GetStateHash(), Is.EqualTo(hash));
        Assert.That(StateChangeSet<TrackedTable<EncodingProbe>>.CaptureForTransition(parent, parent).ToJson(),
            Is.EqualTo(delta.ToJson()));
        parent.ValidateNotMutated();
    }

    [TestCase(71)]
    [TestCase(2039)]
    public void FinalizedBranchesMatchIndependentReplay(int seed)
    {
        var random = new Random(seed);
        var parent = new BranchTable();
        var replica = new BranchTable();
        var frozenReplica = new BranchTable();
        parent.Freeze();
        for (int i = 0; i < 256; i++)
        {
            var branch = new TrackedStateClone<BranchTable>(parent);
            var key = random.Next(12).ToString();
            var other = random.Next(12).ToString();
            var action = random.Next(8);
            void Edit(BranchTable table)
            {
                switch (action)
                {
                    case 0: table.Rows.Remove(key); break;
                    case 1: table.Rows[key] = new BranchRow(); break;
                    case 2 when table.Rows.TryGetValue(other, out var alias): table.Rows[key] = alias; break;
                    case 3 when table.Rows.TryGetValue(key, out var row): table.Queue.Add(row); break;
                    case 4 when table.Queue.Count > 0: table.Queue.RemoveAt(0); break;
                    case 5 when table.Queue.Count > 0: table.Queue[0].Properties[key] = other; break;
                    case 6: table.Selected = table.Rows.TryGetValue(key, out var selected) ? selected : null; break;
                    case 7 when table.Selected != null: table.Selected.Properties.Clear(); break;
                }
            }

            var expected = (BranchTable)replica.Clone();
            Edit(expected);
            Edit(branch.Value);
            var delta = i % 4 == 0
                ? StateChangeSet<BranchTable>.CaptureForTransition(parent, branch.Value)
                : branch.CaptureForTransition();
            if (delta.Count != 0)
            {
                parent = branch.Value;
                Assert.That(parent.IsFrozen, Is.True);
            }

            var decoded = StateChangeSet<BranchTable>.FromJson(delta.ToJson());
            replica = decoded.Apply(replica);
            frozenReplica = decoded.ApplyForTransition(frozenReplica);
            var where = $"seed {seed}, step {i}";
            Assert.That(frozenReplica.IsFrozen, Is.True);
            Assert.That(frozenReplica.StringRepresentation(), Is.EqualTo(expected.StringRepresentation()), where);
            Assert.That(replica.StringRepresentation(), Is.EqualTo(expected.StringRepresentation()), where);
            Assert.That(parent.GetStateHash(), Is.EqualTo(expected.GetStateHash()), where);
            Assert.That(parent.StringRepresentation(), Is.EqualTo(expected.StringRepresentation()), where);
        }
    }

    [Test]
    public void FrozenReplayRejectsWrongParentAndTamperedEdit()
    {
        var parent = new BranchTable();
        parent.FreezeForTransition();
        var branch = new TrackedStateClone<BranchTable>(parent);
        branch.Value.Rows["a"] = new BranchRow { Properties = { ["key"] = "original" } };
        var delta = branch.CaptureForTransition();
        Assert.Throws<InvalidOperationException>(() => delta.ApplyForTransition(branch.Value));
        var corrupt = StateChangeSet<BranchTable>.FromJson(delta.ToJson().Replace("original", "corrupt"));
        Assert.Throws<InvalidOperationException>(() => corrupt.ApplyForTransition(parent));
        Assert.That(parent.Rows, Is.Empty);
    }
}
