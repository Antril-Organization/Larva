import re
import sys

words = ["alpha", "beta", "gamma", "delta", "error", "warning", "request", "timeout"]
log = []
seed = 42
for i in range(int(sys.argv[1])):
    seed = (seed * 1103515245 + 12345) & 2147483647
    r = seed >> 8
    log.append(f"2026-12-{r % 28 + 1:02} {words[r % 8]} user{r % 1000}@mail{r % 7}.org took {r % 5000}ms /api/v{r % 3}/items/{i}\n")
text = "".join(log)
for pattern in [r"\d{4}-\d{2}-\d{2}", r"[a-z0-9]+@[a-z0-9]+\.org", "error|timeout|warning", r"/api/v[12]/items/(\d+)", r"took (\d{4})ms"]:
    spans = [m.end() - m.start() for m in re.finditer(pattern, text)]
    print(pattern, len(spans), sum(spans))
print(len(re.sub(r"user(\d+)@", r"<\1>", text)))
