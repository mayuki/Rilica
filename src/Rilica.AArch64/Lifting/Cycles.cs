using System.Runtime.InteropServices;

namespace Rilica.AArch64.Lifting;

/// <summary>What comes from each other, however far around.</summary>
internal static class Cycles
{
    private sealed class Place<T>(T item, int number, IEnumerator<T> sources)
    {
        public T Item => item;

        public int Number { get; } = number;

        public IEnumerator<T> Sources => sources;

        /// <summary>The first of the open ones that this one comes from, as far as is known.</summary>
        public int First { get; set; } = number;

        public bool IsOpen { get; set; } = true;
    }

    /// <summary>
    /// Divides items into groups of which each comes from all others of its group. Most are alone in theirs. A group comes after
    /// all others that it comes from.
    /// </summary>
    /// <param name="items">The items.</param>
    /// <param name="sourcesOf">What an item comes from, of the items or of others, which are divided as well.</param>
    /// <remarks>
    /// This is Tarjan's way to find the strongly connected components of a graph, which looks at each item and each source once.
    /// The way through the graph is a list and not calls, as it is as long as the function in the worst case.
    /// </remarks>
    public static List<T[]> Of<T>(IEnumerable<T> items, Func<T, IEnumerable<T>> sourcesOf)
        where T : class
    {
        var groups = new List<T[]>();
        var places = new Dictionary<T, Place<T>>(ReferenceEqualityComparer.Instance);
        var open = new List<Place<T>>();
        var way = new Stack<Place<T>>();
        foreach (var item in items)
        {
            if (!places.ContainsKey(item))
            {
                Enter(item);
            }

            while (way.TryPeek(out var at))
            {
                if (at.Sources.MoveNext())
                {
                    if (!places.TryGetValue(at.Sources.Current, out var source))
                    {
                        Enter(at.Sources.Current);
                    }
                    else if (source.IsOpen)
                    {
                        at.First = Math.Min(at.First, source.Number);
                    }

                    continue;
                }

                way.Pop();
                if (way.TryPeek(out var user))
                {
                    user.First = Math.Min(user.First, at.First);
                }

                if (at.First == at.Number)
                {
                    int start = open.LastIndexOf(at);
                    foreach (var one in CollectionsMarshal.AsSpan(open)[start..])
                    {
                        one.IsOpen = false;
                    }

                    groups.Add([.. open[start..].Select(static one => one.Item)]);
                    open.RemoveRange(start, open.Count - start);
                }
            }
        }

        return groups;

        void Enter(T item)
        {
            var place = new Place<T>(item, places.Count, sourcesOf(item).GetEnumerator());
            places.Add(item, place);
            open.Add(place);
            way.Push(place);
        }
    }
}
