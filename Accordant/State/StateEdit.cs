// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

internal sealed class StateEdit
{
    private static readonly ConcurrentDictionary<Type, (PropertyInfo Property, bool Shared)[]> Properties = new();

    public string Op { get; set; }
    public string[] Path { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement Value { get; set; }

    internal static (PropertyInfo Property, bool Shared)[] Members(Type type) => Properties.GetOrAdd(type, t =>
        t.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.DeclaringType != typeof(State) && p.GetMethod != null && p.SetMethod != null && p.GetIndexParameters().Length == 0)
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => (p, p.IsDefined(typeof(SharedStateAttribute), false))).ToArray());

    internal static Type ResolveType(Type declared, string name)
    {
        if (State.GetStableTypeName(declared) == name)
        {
            return declared;
        }

        // Only model-declared subtypes can be constructed from persisted data.
        foreach (var attribute in declared.GetCustomAttributes<JsonDerivedTypeAttribute>(false))
        {
            if (declared.IsAssignableFrom(attribute.DerivedType) && State.GetStableTypeName(attribute.DerivedType) == name)
            {
                return attribute.DerivedType;
            }
        }

        throw new NotSupportedException($"Declare {name} on {declared} with JsonDerivedTypeAttribute.");
    }

    internal bool IsValid() =>
        Path != null && Path.Length > 0 && !Path.Contains(null) && (Op switch
        {
            "remove" or "insert" => Value.ValueKind == JsonValueKind.Undefined,
            "new" => Value.ValueKind == JsonValueKind.String,
            "link" => Value.ValueKind == JsonValueKind.Array,
            "set" => Value.ValueKind != JsonValueKind.Undefined,
            _ => false
        });

    internal void Apply(State root)
    {
        object owner = Navigate(root, Path, Path.Length - 1);
        string key = Path[Path.Length - 1];
        if (owner is IDictionary dictionary)
        {
            if (Op == "remove")
            {
                if (!dictionary.Contains(key))
                {
                    throw new JsonException("Missing dictionary key.");
                }

                dictionary.Remove(key);
            }
            else
            {
                dictionary[key] = ReadValue(root, owner.GetType().GetGenericArguments()[1]);
            }
        }
        else if (owner is IList list)
        {
            int index = Index(key);
            Type element = owner.GetType().GetGenericArguments()[0];
            switch (Op)
            {
                case "remove":
                    list.RemoveAt(index);
                    break;
                case "insert":
                    list.Insert(index, element.IsValueType ? Activator.CreateInstance(element) : null);
                    break;
                default:
                    list[index] = ReadValue(root, element);
                    break;
            }
        }
        else
        {
            var member = Member(owner, key);
            member.SetValue(owner, ReadValue(root, member.PropertyType));
        }
    }

    private object ReadValue(State root, Type type)
    {
        switch (Op)
        {
            case "new":
                return Activator.CreateInstance(ResolveType(type, Value.GetString()), nonPublic: true);
            case "link":
                var target = Value.Deserialize<string[]>();
                return Navigate(root, target, target.Length);
            case "set":
                // Older change sets wrote shared byte lists as JSON number arrays.
                if (type == typeof(List<byte>) && Value.ValueKind == JsonValueKind.String)
                {
                    return new List<byte>(Value.GetBytesFromBase64());
                }

                return Value.Deserialize(type);
            default:
                throw new JsonException("Invalid state edit.");
        }
    }

    private static object Navigate(State root, string[] path, int length)
    {
        object current = root;
        for (int i = 0; i < length; i++)
        {
            string key = path[i];
            switch (current)
            {
                case IDictionary dictionary:
                    current = dictionary[key];
                    break;
                case IList list:
                    current = list[Index(key)];
                    break;
                case State:
                    var member = Member(current, key);
                    if (member.IsDefined(typeof(SharedStateAttribute), false))
                    {
                        throw new JsonException("Shared state must be replaced, never edited in place.");
                    }

                    current = member.GetValue(current);
                    break;
                default:
                    throw new JsonException("Invalid state edit path.");
            }
        }

        return current;
    }

    private static PropertyInfo Member(object owner, string key) =>
        Members(owner.GetType()).SingleOrDefault(p => p.Property.Name == key).Property
        ?? throw new JsonException($"Unknown state property '{key}'.");

    private static int Index(string key) => int.Parse(key, NumberStyles.None, CultureInfo.InvariantCulture);
}
