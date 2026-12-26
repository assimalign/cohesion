using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Reads a list by position. Planning and executing a statement ask small questions of many short
/// lists; these methods answer them without an enumerator or an iterator for each question.
/// </summary>
internal static class SqlListExtensions
{
    /// <summary>
    /// Creates the array of <paramref name="count"/> ascending ordinals that begins at <paramref name="start"/>.
    /// </summary>
    internal static int[] Ordinals(int start, int count)
    {
        var ordinals = new int[count];
        for (int i = 0; i < ordinals.Length; i++) { ordinals[i] = start + i; }
        return ordinals;
    }

    extension<T>(IReadOnlyList<T> items)
    {
        /// <summary>
        /// Whether an item satisfies <paramref name="match"/>.
        /// </summary>
        public bool Exists(Func<T, bool> match)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (match(items[i])) { return true; }
            }
            return false;
        }

        /// <summary>
        /// Whether every item from position <paramref name="start"/> on satisfies <paramref name="match"/>.
        /// </summary>
        public bool TrueForAll(Func<T, bool> match, int start = 0)
        {
            for (int i = start; i < items.Count; i++)
            {
                if (!match(items[i])) { return false; }
            }
            return true;
        }

        /// <summary>
        /// The first item that satisfies <paramref name="match"/>, or the default value without one.
        /// </summary>
        public T? Find(Func<T, bool> match)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (match(items[i])) { return items[i]; }
            }
            return default;
        }

        /// <summary>
        /// The items that satisfy <paramref name="match"/>, in their order.
        /// </summary>
        public List<T> FindAll(Func<T, bool> match)
        {
            var found = new List<T>();
            for (int i = 0; i < items.Count; i++)
            {
                if (match(items[i])) { found.Add(items[i]); }
            }
            return found;
        }

        /// <summary>
        /// The result of <paramref name="convert"/> for every item, in their order.
        /// </summary>
        public TResult[] MapToArray<TResult>(Func<T, TResult> convert)
        {
            if (items.Count == 0) { return []; }
            var results = new TResult[items.Count];
            for (int i = 0; i < results.Length; i++) { results[i] = convert(items[i]); }
            return results;
        }

        /// <summary>
        /// The result of <paramref name="convert"/> for every item and its position, in their order.
        /// </summary>
        public TResult[] MapToArray<TResult>(Func<T, int, TResult> convert)
        {
            if (items.Count == 0) { return []; }
            var results = new TResult[items.Count];
            for (int i = 0; i < results.Length; i++) { results[i] = convert(items[i], i); }
            return results;
        }

        /// <summary>
        /// A copy of the items that the caller may change.
        /// </summary>
        public T[] CopyToArray()
        {
            if (items.Count == 0) { return []; }
            var copy = new T[items.Count];
            for (int i = 0; i < copy.Length; i++) { copy[i] = items[i]; }
            return copy;
        }
    }

    extension(IReadOnlyList<string> names)
    {
        /// <summary>
        /// Whether the list holds <paramref name="name"/> in any casing.
        /// </summary>
        public bool ContainsName(string name)
        {
            for (int i = 0; i < names.Count; i++)
            {
                if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase)) { return true; }
            }
            return false;
        }
    }

    extension<T>(HashSet<T> set)
    {
        /// <summary>
        /// Reports whether an element of the set satisfies <paramref name="match"/>.
        /// </summary>
        public bool Exists(Func<T, bool> match)
        {
            foreach (var item in set)
            {
                if (match(item)) { return true; }
            }
            return false;
        }

        /// <summary>
        /// Reports whether every element of the set satisfies <paramref name="match"/>.
        /// </summary>
        public bool TrueForAll(Func<T, bool> match)
        {
            foreach (var item in set)
            {
                if (!match(item)) { return false; }
            }
            return true;
        }
    }

    extension(object?[] values)
    {
        /// <summary>
        /// Whether a value of the key is null, so that the key matches no row.
        /// </summary>
        public bool HasNull() => Array.IndexOf(values, null) >= 0;
    }
}
