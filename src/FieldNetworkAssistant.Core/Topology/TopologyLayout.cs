namespace FieldNetworkAssistant.Core.Topology;

/// <summary>The top left corner of a node.</summary>
public readonly record struct NodePosition(double X, double Y);

public sealed record LayoutResult(IReadOnlyDictionary<string, NodePosition> Positions, double Width, double Height);

/// <summary>
/// Places the graph as trees: the default gateway, or else the best connected piece of infrastructure, on top and
/// what hangs off it below. End devices
/// of one parent are arranged in a block, so that a switch with forty cameras stays readable.
/// </summary>
public static class TopologyLayout
{
    public const double NodeWidth = 170;
    public const double NodeHeight = 54;
    public const double HorizontalGap = 22;
    public const double VerticalGap = 56;
    private const double BlockGap = 16;
    private const double Margin = 20;
    private const int MaxBlockColumns = 6;

    private sealed class Branch
    {
        public required string Id { get; init; }

        public List<Branch> Children { get; } = [];

        public List<string> Leaves { get; } = [];

        public double Width { get; set; }
    }

    public static LayoutResult Arrange(TopologyGraph graph)
    {
        var neighbors = graph.Nodes.ToDictionary(n => n.Id, _ => new List<string>());
        foreach (var edge in graph.Edges)
        {
            if (neighbors.TryGetValue(edge.From, out var from) && neighbors.TryGetValue(edge.To, out var to))
            {
                from.Add(edge.To);
                to.Add(edge.From);
            }
        }

        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        var order = graph.Nodes
            .OrderByDescending(n => n.IsGateway)
            .ThenByDescending(n => n.IsInfrastructure)
            .ThenByDescending(n => neighbors[n.Id].Distinct().Count(o => nodes[o].IsInfrastructure))
            .ThenByDescending(n => neighbors[n.Id].Count)
            .ThenBy(n => n.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n.Id, StringComparer.Ordinal)
            .ToList();

        var placed = new HashSet<string>();
        var roots = new List<Branch>();
        var alone = new List<string>();
        foreach (var node in order)
        {
            if (placed.Contains(node.Id))
            {
                continue;
            }

            if (neighbors[node.Id].Count == 0)
            {
                alone.Add(node.Id);
                placed.Add(node.Id);
                continue;
            }

            // Breadth first, so that every node hangs on its shortest path from the root.
            var root = new Branch { Id = node.Id };
            placed.Add(node.Id);
            var queue = new Queue<Branch>([root]);
            while (queue.Count > 0)
            {
                var branch = queue.Dequeue();
                var next = neighbors[branch.Id].Distinct().Where(id => !placed.Contains(id))
                    .OrderBy(id => nodes[id].Label, StringComparer.OrdinalIgnoreCase).ThenBy(id => id, StringComparer.Ordinal).ToList();
                foreach (var id in next)
                {
                    placed.Add(id);
                    var further = neighbors[id].Any(o => o != branch.Id && !placed.Contains(o));
                    if (further || nodes[id].IsInfrastructure)
                    {
                        var child = new Branch { Id = id };
                        branch.Children.Add(child);
                        queue.Enqueue(child);
                    }
                    else
                    {
                        branch.Leaves.Add(id);
                    }
                }
            }

            roots.Add(root);
        }

        var positions = new Dictionary<string, NodePosition>();
        var x = Margin;
        double bottom = Margin;
        foreach (var root in roots)
        {
            Measure(root);
            Place(root, x, Margin);
            x += root.Width + (HorizontalGap * 3);
        }

        // Nodes without any known link go in rows below everything.
        if (alone.Count > 0)
        {
            var width = Math.Max(x - Margin, (NodeWidth + HorizontalGap) * MaxBlockColumns);
            var columns = Math.Max(1, (int)(width / (NodeWidth + HorizontalGap)));
            var top = roots.Count == 0 ? Margin : bottom + VerticalGap;
            for (var i = 0; i < alone.Count; i++)
            {
                Put(alone[i], Margin + (i % columns * (NodeWidth + HorizontalGap)), top + (i / columns * (NodeHeight + BlockGap)));
            }
        }

        var right = positions.Count == 0 ? 0 : positions.Values.Max(p => p.X) + NodeWidth;
        return new LayoutResult(positions, positions.Count == 0 ? 0 : right + Margin, positions.Count == 0 ? 0 : bottom + Margin);

        void Put(string id, double left, double top)
        {
            positions[id] = new NodePosition(left, top);
            bottom = Math.Max(bottom, top + NodeHeight);
        }

        static int Columns(int leaves) => leaves == 0 ? 0 : Math.Min(MaxBlockColumns, (int)Math.Ceiling(Math.Sqrt(leaves)));

        static double BlockWidth(int columns) => columns == 0 ? 0 : (columns * NodeWidth) + ((columns - 1) * BlockGap);

        void Measure(Branch branch)
        {
            foreach (var child in branch.Children)
            {
                Measure(child);
            }

            var parts = branch.Children.Select(c => c.Width).ToList();
            if (branch.Leaves.Count > 0)
            {
                parts.Add(BlockWidth(Columns(branch.Leaves.Count)));
            }

            branch.Width = Math.Max(NodeWidth, parts.Sum() + (Math.Max(0, parts.Count - 1) * HorizontalGap));
        }

        void Place(Branch branch, double left, double top)
        {
            Put(branch.Id, left + ((branch.Width - NodeWidth) / 2), top);
            var columns = Columns(branch.Leaves.Count);
            var block = BlockWidth(columns);
            var used = branch.Children.Sum(c => c.Width) + block;
            var count = branch.Children.Count + (columns > 0 ? 1 : 0);
            var cursor = left + ((branch.Width - used - (Math.Max(0, count - 1) * HorizontalGap)) / 2);
            var below = top + NodeHeight + VerticalGap;
            for (var i = 0; i < branch.Leaves.Count; i++)
            {
                Put(branch.Leaves[i], cursor + (i % columns * (NodeWidth + BlockGap)), below + (i / columns * (NodeHeight + BlockGap)));
            }

            if (columns > 0)
            {
                cursor += block + HorizontalGap;
            }

            foreach (var child in branch.Children)
            {
                Place(child, cursor, below);
                cursor += child.Width + HorizontalGap;
            }
        }
    }
}
