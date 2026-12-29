# Understanding State

> **TL;DR**: State is the external observer's view of your system — what you need to know to define what operations should do. Keep it minimal: only track what's necessary to specify behavior.

---

## What is State?

When you write a spec, you need to describe what persists between operations. That's state.

But here's an important distinction: spec state is not the internal implementation state. It's what an **external observer** would see — the information you need to answer: "Given the current state and this request, what should happen?"

Consider a real banking system. The implementation might involve Entity Framework, SQL Server, connection pools, caching layers, retry policies, and thousands of lines of infrastructure code. But from the outside, what do you actually need to know to understand withdraw behavior?

Just the account balances.

```csharp
[State]
public partial class BankState
{
    public Dictionary<string, decimal> Accounts { get; set; } = new();
}
```

That's the entire spec state for a bank account system. A dictionary mapping account IDs to balances. The spec doesn't care *how* the balance is stored — whether it's in SQL Server, PostgreSQL, or a flat file. It only cares *that* accounts have balances.

This asymmetry is deliberate. The spec captures the **semantics** — what should happen. The implementation handles the **mechanics** — how it happens.

---

## State Should Be Minimal

A good spec state includes exactly what operations need to determine their outcomes — nothing more.

When deciding whether to include something in state, ask yourself: "Will any operation need this to determine its response?" If yes, include it. If no, leave it out.

Simpler state has real benefits:

- **Easier to read and review.** A 10-line state class is easier to trust than a 200-line one.
- **Fewer states to explore.** Accordant generates tests by exploring the state space. Simpler state means smaller state space, which means faster, more focused test generation.
- **Higher confidence.** When the spec is simple, you can look at it and *know* it's correct.
- **Implementation independence.** You can swap databases, add caching, refactor internals — and the spec stays the same, because it only captures the observable behavior, not the implementation details.

---

## State Transitions and the ThenState Pattern

In Accordant, operations don't modify the current state directly. Instead, they return **expected outcomes** that describe both what the response should look like and what the next state should be.

Here's a complete operation:

```csharp
spec.Operation<CreateAccountRequest, CreateAccountResponse>("CreateAccount", (request, state) =>
{
    if (state.Accounts.ContainsKey(request.AccountId))
    {
        return Expect.That<CreateAccountResponse>(r => r.IsConflict)
                     .SameState();
    }

    return Expect.That<CreateAccountResponse>(r => r.IsSuccess && r.Balance == 0)
                 .ThenState<BankState>(nextState => nextState.Accounts[request.AccountId] = 0);
});
```

Two patterns appear here:

- **`.SameState()`** means the operation doesn't change state. Use this for errors (like the conflict case above) or read-only operations (like GetBalance).

- **`.ThenState(nextState => ...)`** means the operation transitions to a new state. The lambda receives a cloned copy of the current state, which you can modify to describe the next state.

The original state stays untouched — you're describing a transition on a clone, not mutating the pre-operation state.

Under the hood, state objects follow a **create → modify → freeze** lifecycle. When first created (or cloned), a state object is mutable — you can set properties freely. Once the framework is done with setup, it freezes the state, after which it's treated as immutable. The only way forward from a frozen state is to clone it, producing a fresh mutable copy.

---

## How Cloning Works

When you write `.ThenState(nextState => ...)`, the `nextState` parameter is already a **clone** of the current state. You can mutate it freely — you're not touching the original.

```csharp
.ThenState<BankState>(nextState => nextState.Accounts[accountId] = newBalance)
```

This makes state transitions easy to write. You don't need to manually copy anything or worry about accidentally modifying the pre-operation state.

### Advanced: ThenStateWithMap

For more complex states where objects reference other objects (a graph structure), there's a variant that provides a mapping from original objects to their clones:

```csharp
.ThenStateWithMap<MyState>((nextState, objectMap) => { ... })
```

The `objectMap` lets you translate references from the original object graph to the cloned graph. Most specs use flat dictionaries and lists and won't need this — but it's available for advanced scenarios.

---

## How State Works Internally

Under the hood, Accordant needs to do several things with state objects:

- **Clone them** — to create fresh copies for `.ThenState(...)` transitions
- **Hash them** — to detect whether we've visited this state before during exploration
- **Compare them** — to deduplicate equivalent states
- **Freeze them** — to lock state after setup, preventing accidental mutation

### Using [State]

For most specs, the easiest approach is to use the `[State]` attribute with a partial class:

```csharp
[State]
public partial class BankState
{
    public Dictionary<string, decimal> Accounts { get; set; } = new();
}
```

The `[State]` attribute triggers a **source generator** that handles all of the above automatically. You just define your data as properties, and it generates:

- **Deep cloning** — each property is cloned according to its type (deep copy for collections and nested `[State]` objects, value copy for primitives)
- **Efficient hashing** — field values are hashed directly using XxHash64
- **Freeze propagation** — nested `[State]` objects and collections are recursively frozen
- **String representation** — a deterministic text form for debugging and diagnostics

Two states with the same property values will produce the same hash. This is how Accordant knows it's already explored a particular state and doesn't need to explore it again.

**A note on dictionaries:** Dictionary keys are sorted during hashing and serialization to ensure the same logical state always produces the same result regardless of insertion order. Supported key types are `string`, `int`, `long`, and `Guid`.

### Large Values and [SharedState]

Sometimes state includes large values — like binary image data — where full deep cloning and hashing would be expensive. For these cases, you can use `[SharedState]`:

```csharp
[State]
public partial class ImageState
{
    public string Name { get; set; }
    
    [SharedState(nameof(ContentFingerprint))]
    public List<byte> Content { get; set; }
    
    // Fingerprint used for hashing instead of processing the whole list
    public string ContentFingerprint => Content == null 
        ? null 
        : Convert.ToHexString(Content.ToArray());
}
```

The `[SharedState]` attribute tells Accordant to:
- **Shallow copy** the property during cloning (reference preservation)
- Use the specified **fingerprint property** for hashing instead of processing the full value

**Important:** Since the value is shared by reference across clones, you must treat it as immutable — never modify it after it's set. If you need to change the value, create a new one.

This keeps cloning and hashing fast while still correctly detecting distinct states.

---

## Capturing a chosen successor

An operation can admit several successors for the same response. To reconstruct
the one you chose, capture the **state transition**, not the operation:

```csharp
var branch = new TrackedStateClone<CartState>(parent);
branch.Value.Items.RemoveAt(0);
branch.Value.Items[0].Quantity++;
var changes = branch.Capture();

string json = changes.ToJson();
var restored = StateChangeSet<CartState>.FromJson(json).Apply(parent);
```

If the successor already exists, use
`StateChangeSet<CartState>.Capture(parent, successor)` instead. Both paths
compare the final graphs, so reverting an edit leaves no trace. The tracked
clone also retains the clone map to align shifted list elements. For example,
the dequeue above need not rewrite every surviving item. Discard the branch
after capture.

### Opting into collection tracking

Ordinary `List<T>` and `Dictionary<TKey, TValue>` still work. To avoid comparing
every scalar in a large collection, opt in one property at a time:

```csharp
public StateDictionary<string, string> Metadata { get; set; } = new();
public StateList<int?> Scores { get; set; } = new();
```

These collections implement the dictionary and list interfaces, not every
concrete BCL method. On a direct clone, the dictionary records touched keys;
the list records written indices and where inserts or removals first shifted
the sequence. Capture compares the final values, not a log of intermediate
writes. Sequence alignment may still scan a suffix. If the parent changed,
the collection was replaced, or a dictionary was cleared, capture can fall
back to structural comparison.

On a generated clone, scalar `StateList` and `StateDictionary` properties
share immutable tree nodes. Each side gets an independent builder. The first
fork publishes the current tree, and writes copy affected paths rather than
the entire collection. This trades extra storage and tree lookups for
cheaper branching. Dictionary enumeration uses insertion slots, not hash order.

### Forking collections of mutable objects

`new TrackedStateClone<T>(frozenParent)` can defer copying the elements of
`StateDictionary<string, TRow>` and `StateList<TRow>` for generated state
graphs, including nested objects, shared references and cycles. Reading a
row copies its direct state fields and ordinary collections, but entries
in its own tracked collections can remain deferred.

For example, `branch.Value.Rows["42"].Properties["owner"] = "Alice"`
copies row 42 and its ordinary properties dictionary on first access. Every
path to that row in the same branch gets the same copy. Reads count too:
enumerating all values exposes all rows. Key enumeration does not. When the
parent is a tree, capture can use the slots exposed or edited on the branch.
When the parent contains aliases or cycles, capture checks the graph so an
edit through a different path isn't missed. Hashing and capture can inspect
unexposed entries without cloning them. They follow the branch's copy of a
shared descendant even when the containing entry has not been read.

The parent must stay frozen. The branch can retain the parent and its clone
map until the branch is frozen or discarded. In a tree, the first successor
freeze isolates inherited entries in private frozen templates. Later forks
reuse their payloads with distinct identities per graph. When nested entries
may have back edges or aliases, publication resolves inherited references
through the branch map before releasing it. This can copy the whole graph. A
model-facing read of an inherited frozen row makes a frozen copy local to
that graph, shared by every alias. Even mutations of ordinary dictionaries
in that copy cannot affect siblings. As elsewhere, `[SharedState]` data must
be immutable. Use `ValidateNotMutated()` to detect invalid frozen writes.
`Apply()` also defers eligible entries when replaying against a frozen parent.
`Clone()`, `CloneWithMap()` and tracked clones of unfrozen parents still use
eager state-object cloning. Ordinary collections don't opt in.

For private execution where the model guarantees immutability, use
`FreezeForTransition()` instead of `Freeze()`. It skips validation fingerprints
throughout the graph, including lazily exposed copies. `ValidateNotMutated()`
throws `InvalidOperationException` on transition-only states; use ordinary
`Freeze()` to establish a baseline before relying on validation. Calling
`StringRepresentation()` explicitly still works but does not enable validation.
After the first successor isolates inherited entries, transition freezes of
tracked tree forks reuse untouched private slots. They inspect assigned and
exposed rows and isolate the previous generation's public rows. Aliased
graphs and cycles retain full traversal to preserve identity.

For a private journal, call `branch.CaptureForTransition()` (or
`StateChangeSet<T>.CaptureForTransition(parent, successor)` for a non-branch
successor). Comparison runs before freeze detaches the mutation journal.
If `Count` is zero, discard the candidate and retain the parent. Otherwise
the candidate is now transition-frozen and its verified-on-replay hash is
cached for the next commit. Publish only after persistence succeeds. Use
`ApplyForTransition(parent)` to verify both hashes and return a transition-
frozen successor during recovery. Ordinary `Capture()` and `Apply()` do
not freeze the successor.

Computing uncached hashes still visits the graph. For deferred generated
leaves with scalar fields, arrays, lists and ordinary dictionaries, hashing
incrementally reuses the encoded field bytes of unchanged leaves. This
avoids re-sorting and re-encoding their contents but retains those bytes in
memory. Exposed mutable rows are encoded afresh; shared-state members and
tracked dictionaries inside leaves use the ordinary streaming path. Reference
IDs are always assigned in traversal order, so hashes and persisted change
sets use the same XxHash64 byte stream as eager clones. All bytes still pass
through the hasher; this is not a changed-rows-only hash.

For ordinal tracked string-to-string maps and frozen tracked state maps,
the first hash builds a sorted index shared by later forks. Subsequent
writes update that index and hashing streams the same bytes as an ordinary
map without sorting again. This is not a constant-time hash: it still reads
all the entries and the index consumes additional memory.
Only branch from a stable parent; separate branches may be modified
independently, not concurrently by multiple writers on the same branch.

Run the longer seeded differential suites separately so NUnit selects each
explicit test:

```text
dotnet test Tests/Accordant.Tests --filter FullyQualifiedName~ExtendedCollectionFuzz
dotnet test Tests/Accordant.Tests --filter FullyQualifiedName~ExtendedFrozenBranchFuzz
dotnet test Tests/Accordant.Tests --filter FullyQualifiedName~ExtendedNestedBranchFuzz
```

Keep the parent stable (preferably frozen) and do not mutate either graph during
capture. The change set holds neither graph. `Apply` checks the parent hash,
edits a fresh clone, checks the result hash and returns it unfrozen. It never
runs an operation, trigger or choice function. Only load trusted documents:
the hashes are consistency checks, not authentication.

For synchronous `ThenState` execution, `TrackedTransition.Generate` returns
the selected fork when available. Use its `Capture()` only if the final
successor is still that fork; otherwise compare the actual final state using
`StateChangeSet<T>.Capture`. Map-based transitions retain eager semantics.

Version 1 targets generated `State` classes with read/write properties,
primitive values, strings, enums, decimal, GUIDs, `DateTime`, `DateTimeOffset`,
`TimeSpan`, nullable scalars, lists and ordinal string-keyed dictionaries.
State references can be shared or cyclic. Register newly constructed derived
states with `[JsonDerivedType]` on the declared type. Byte arrays and
`[SharedState]` byte lists are replaced as base64 units (older number arrays
are still readable); never mutate shared data in
place. Other collection types, tuples and arbitrary shared objects are not
supported. Use the concrete root type.

The format uses property names, dictionary keys and list indices, not assembly
versions. It requires compatible state hashes. Adding a property can change
those hashes even with a default value; migrate or rebaseline before replaying
across such a schema change. `RebaseForSchemaMigration` reapplies trusted
edits against the upgraded parent and creates new checks. It cannot verify
the old hashes: independently check the old journal, its hash chain and the
additive schema change first. Dense changes can exceed a full snapshot in size.

## Next Steps

- **See states in action** → [Overview](../index.md)
- **Define operations on state** → [Tutorial 1: Your First Spec](../tutorials/01-your-first-spec.md)
- **Understand the broader picture** → [What is Model-Based Testing?](what-is-model-based-testing.md)
