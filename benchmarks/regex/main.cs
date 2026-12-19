using System.Text;
using System.Text.RegularExpressions;

int lines = int.Parse(args[0]);
string[] words = ["alpha", "beta", "gamma", "delta", "error", "warning", "request", "timeout"];
var log = new StringBuilder();
uint seed = 42;
for (int i = 0; i < lines; i++)
{
    seed = (seed * 1103515245 + 12345) & 2147483647;
    uint r = seed >> 8;
    log.Append($"2026-12-{r % 28 + 1:D2} {words[r % 8]} user{r % 1000}@mail{r % 7}.org took {r % 5000}ms /api/v{r % 3}/items/{i}\n");
}
string text = log.ToString();
string[] patterns = [@"\d{4}-\d{2}-\d{2}", @"[a-z0-9]+@[a-z0-9]+\.org", "error|timeout|warning", @"/api/v[12]/items/(\d+)", @"took (\d{4})ms"];
foreach (string pattern in patterns)
{
    long length = 0;
    int count = 0;
    foreach (Match match in new Regex(pattern, RegexOptions.Compiled).Matches(text))
    {
        length += match.Length;
        count++;
    }
    Console.WriteLine($"{pattern} {count} {length}");
}
Console.WriteLine(new Regex(@"user(\d+)@", RegexOptions.Compiled).Replace(text, "<$1>").Length);
