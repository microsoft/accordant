// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.Accordant;

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel;
using System.IO.Hashing;
using System.Linq;
using System.Text;
using System.Threading;

/// <summary>Runtime support for generated state hash implementations.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class StateDictionaryHash
{
    /// <summary>
    /// Appends the ordinal entries after the generated null tag and count.
    /// Preserves the byte stream of the ordinary dictionary hash.
    /// </summary>
    public static void AppendStringEntries(XxHash64 hasher, StateDictionary<string, string> map)
    {
        if (map.Count == 0)
        {
            return;
        }

        IEnumerable<KeyValuePair<string, string>> ordered;
        if (ReferenceEquals(map.Comparer, StringComparer.Ordinal) ||
            ReferenceEquals(map.Comparer, EqualityComparer<string>.Default))
        {
            var root = Volatile.Read(ref map.HashOrder);
            if (root == null)
            {
                root = map.ToImmutableSortedDictionary(StringComparer.Ordinal);
                Interlocked.CompareExchange(ref map.HashOrder, root, null);
            }

            ordered = root;
        }
        else
        {
            // The spelling supplied to an update need not be the stored key.
            ordered = map.OrderBy(pair => pair.Key, StringComparer.Ordinal);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            int used = 0;
            foreach (var pair in ordered)
            {
                Append(hasher, buffer, ref used, pair.Key);
                Append(hasher, buffer, ref used, pair.Value);
            }

            hasher.Append(buffer.AsSpan(0, used));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static void Append(XxHash64 hasher, byte[] buffer, ref int used, string value)
    {
        int length = value == null ? 0 : Encoding.UTF8.GetByteCount(value);
        if (buffer.Length - used < 5 || length > buffer.Length - used - 5)
        {
            hasher.Append(buffer.AsSpan(0, used));
            used = 0;
        }

        buffer[used++] = value == null ? (byte)0 : (byte)1;
        if (value == null)
        {
            return;
        }

        if (length > buffer.Length - 5)
        {
            hasher.Append(buffer.AsSpan(0, used));
            used = 0;
            State.AppendLengthPrefixedString(hasher, value);
            return;
        }

        // Match BitConverter.GetBytes(length) in State.AppendLengthPrefixedString.
        if (BitConverter.IsLittleEndian)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(used), length);
        }
        else
        {
            BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(used), length);
        }

        used += sizeof(int);
        used += Encoding.UTF8.GetBytes(value, 0, value.Length, buffer, used);
    }
}
