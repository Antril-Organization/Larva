using System.Text.Encodings.Web;
using System.Text.Json;

int n = int.Parse(args[0]);
var options = new JsonSerializerOptions { IncludeFields = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
var items = new List<Item>();
uint seed = 42;
for (int i = 0; i < n; i++)
{
    var item = new Item { id = i, name = $"item \"{i}\"", active = i % 3 == 0, scores = new int[5] };
    for (int k = 0; k < 5; k++)
    {
        seed = (seed * 1103515245 + 12345) & 2147483647;
        item.scores[k] = (int)(seed % 1000);
    }
    items.Add(item);
}
string text = JsonSerializer.Serialize(items, options);
long total = 0;
for (int round = 0; round < 3; round++)
{
    var read = JsonSerializer.Deserialize<List<Item>>(text, options)!;
    foreach (var item in read)
    {
        if (item.active)
            total += item.id;
        foreach (int score in item.scores)
            total += score;
        total += item.name.Length;
    }
    text = JsonSerializer.Serialize(read, options);
}
Console.WriteLine($"{text.Length} {total}");

class Item
{
    public int id;
    public string name = "";
    public bool active;
    public int[] scores = [];
}
