int max = int.Parse(args[0]);
Console.WriteLine($"stretch tree of depth {max + 1} check: {Check(Make(max + 1))}");
var kept = Make(max);
for (int depth = 4; depth <= max; depth += 4)
{
    int trees = 1 << (max - depth + 4), check = 0;
    for (int i = 0; i < trees; i++)
        check += Check(Make(depth));
    Console.WriteLine($"{trees} trees of depth {depth} check: {check}");
}
Console.WriteLine($"long lived tree of depth {max} check: {Check(kept)}");

static Node Make(int depth)
{
    var node = new Node();
    if (depth > 0)
    {
        node.Left = Make(depth - 1);
        node.Right = Make(depth - 1);
    }
    return node;
}

static int Check(Node node) => node.Left is { } left && node.Right is { } right ? 1 + Check(left) + Check(right) : 1;

sealed class Node { public Node? Left, Right; }
