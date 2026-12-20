using System.Text.Json;
using Larva.Build;

namespace Hive
{
    /// <summary>A published version in a registry's index.</summary>
    public sealed record HiveIndexVersion
    {
        public required string Version { get; init; }

        /// <summary>The package file, relative to the package's folder in the registry.</summary>
        public required string File { get; init; }

        /// <summary>The SHA-256 of the package file (hex).</summary>
        public required string Sha256 { get; init; }

        /// <summary>The fingerprint of the key that signed it (null: unsigned).</summary>
        public string? Key { get; init; }

        public HiveDependency[] Dependencies { get; init; } = [];

        /// <summary>What the package is, in its own words (a folder registry is searched by it).</summary>
        public string? Description { get; init; }

        /// <summary>Withdrawn by its author: installed only when a lock already names it.</summary>
        public bool Yanked { get; init; }
    }

    /// <summary>A package a search found: its newest version (not withdrawn, not a pre-release, when it has one) and what it is.</summary>
    public sealed record HiveFound(string Package, string? Version, string? Description);

    /// <summary>What a registry answers to a search: the packages, best first, and how many there are in all.</summary>
    public sealed record HiveSearch(HiveFound[] Packages, int Total);

    /// <summary>
    /// <c>Author/Name/index.json</c> in a registry: every published version, and the public keys (by fingerprint) that sign
    /// them. A registry is only files, so a folder or any static web server can be one.
    /// </summary>
    public sealed record HiveIndex
    {
        public required string Package { get; init; }
        public Dictionary<string, string> Keys { get; init; } = [];
        public List<HiveIndexVersion> Versions { get; init; } = [];

        public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, HiveManifest.Json);

        /// <summary>The version to show for the package: the newest not withdrawn and not a pre-release, else the newest left.</summary>
        public HiveIndexVersion? Newest() => Versions.Where(v => SemanticVersion.Parse(v.Version) is not null)
            .OrderBy(v => v.Yanked).ThenBy(v => SemanticVersion.Parse(v.Version)!.IsPreRelease).ThenByDescending(v => SemanticVersion.Parse(v.Version)!).FirstOrDefault();

        public static HiveIndex Parse(byte[] bytes, string package)
        {
            try
            {
                var index = JsonSerializer.Deserialize<HiveIndex>(bytes, HiveManifest.Json) ?? throw new HiveException($"the index of {package} is empty");
                index = index with { Keys = index.Keys ?? [], Versions = index.Versions ?? [] };
                foreach (var version in index.Versions)
                {
                    if (version?.Version is null || version.File is null || version.Sha256 is null)
                        throw new HiveException($"the index of {package} is not valid: a version has no `version`, `file` or `sha256`");
                    foreach (var dependency in version.Dependencies ?? [])
                    {
                        if (dependency?.Package is null || PackageReference.Parse(dependency.Package) is not { Version: null })
                            throw new HiveException($"the index of {package} is not valid: {version.Version} needs `{dependency?.Package}`, which is not a package (Author/Name)");
                    }
                }
                return index;
            }
            catch (JsonException e)
            {
                throw new HiveException($"the index of {package} is not valid: {e.Message}");
            }
        }
    }

    /// <summary>Where packages are published and fetched from (see <see cref="HiveSettings.Providers"/>).</summary>
    public abstract class HiveProvider
    {
        public abstract string Address { get; }

        /// <summary>A package's index, or null when the registry does not have the package.</summary>
        public abstract HiveIndex? Index(PackageReference package);

        /// <summary>The bytes of a package file named in the index.</summary>
        public abstract byte[] Download(PackageReference package, HiveIndexVersion version);

        /// <summary>Adds a version to the registry (its index updated).</summary>
        public abstract void Publish(PackageReference package, HiveIndexVersion version, byte[] file, string? publicKey);

        /// <summary>The packages whose name or description has every word of <paramref name="text"/> (all of them when empty), <paramref name="limit"/> at most.</summary>
        public virtual HiveSearch Search(string text, int limit) => throw new HiveException($"{Address} cannot be searched");

        /// <summary>Withdraws a version (or takes it back): new installs skip it, projects whose lock pins it still get it.</summary>
        public virtual void SetYanked(PackageReference package, string version, bool yanked) => throw new HiveException($"{Address} cannot withdraw versions");

        /// <summary>
        /// A provider from how a project names it: a folder (relative to <paramref name="baseFolder"/>), <c>file:</c> and a
        /// folder, an <c>https://</c> address, or a host and path (<c>antril.org/hive</c>, read as https).
        /// </summary>
        public static HiveProvider Parse(string text, string baseFolder)
        {
            text = text.Trim();
            if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                return new HiveFolderProvider(Path.GetFullPath(Path.Combine(baseFolder, FilePath(text[5..]))));
            if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return new HiveHttpProvider(new Uri(text.TrimEnd('/') + "/"));
            string local = Path.GetFullPath(Path.Combine(baseFolder, text));
            if (Directory.Exists(local) || text.StartsWith('.') || Path.IsPathRooted(text))
                return new HiveFolderProvider(local);
            return new HiveHttpProvider(new Uri("https://" + text.TrimEnd('/') + "/"));
        }

        /// <summary>
        /// The folder after <c>file:</c>: a path (<c>file:../registry</c>, <c>file:/srv/hive</c>, <c>file:C:/hive</c>) or a
        /// file URL's (<c>file:///srv/hive</c>, <c>file:///C:/hive</c>). A POSIX path keeps its leading slash.
        /// </summary>
        public static string FilePath(string text)
        {
            if (text.StartsWith("//", StringComparison.Ordinal))
                text = text[2..]; // file:// and an empty host
            if (text.Length >= 3 && text[0] == '/' && char.IsAsciiLetter(text[1]) && text[2] == ':')
                text = text[1..]; // /C:/hive
            return text;
        }

        protected static string FolderOf(PackageReference package) => $"{package.Author}/{package.Name}";

        /// <summary>
        /// Adds <paramref name="version"/> to an index. A package's first version brings its key; later ones must be signed
        /// by a key the index already has (a new key is only accepted for a package that has none), so a registry cannot be
        /// used to swap a package's signer quietly.
        /// </summary>
        protected static HiveIndex Add(HiveIndex? index, PackageReference package, HiveIndexVersion version, string? publicKey)
        {
            index ??= new HiveIndex { Package = package.Id };
            if (index.Versions.Any(v => v.Version == version.Version))
                throw new HiveException($"{package.Id} {version.Version} is already published: publish a new version");
            if (version.Key is { } fingerprint)
            {
                if (publicKey is null || HiveKeys.Fingerprint(publicKey) != fingerprint)
                    throw new HiveException("the package's key does not match the key it is published with");
                if (!index.Keys.ContainsKey(fingerprint))
                {
                    if (index.Keys.Count > 0)
                        throw new HiveException($"{package.Id} is signed with other keys ({string.Join(", ", index.Keys.Keys.Select(HiveArchive.Short))}): sign it with one of them");
                    index.Keys[fingerprint] = publicKey;
                }
            }
            else if (index.Keys.Count > 0)
            {
                throw new HiveException($"{package.Id} is signed: an unsigned version cannot be added (set `sign` in HIVE)");
            }
            index.Versions.Add(version);
            index.Versions.Sort((a, b) => SemanticVersion.Parse(a.Version)!.CompareTo(SemanticVersion.Parse(b.Version)));
            return index;
        }
    }

    /// <summary>A registry in a folder: <c>Author/Name/index.json</c> and the package files beside it.</summary>
    public sealed class HiveFolderProvider(string root) : HiveProvider
    {
        public override string Address => root;

        public override HiveIndex? Index(PackageReference package)
        {
            string path = Path.Combine(root, FolderOf(package), "index.json");
            return File.Exists(path) ? HiveIndex.Parse(File.ReadAllBytes(path), package.Id) : null;
        }

        public override byte[] Download(PackageReference package, HiveIndexVersion version)
        {
            if (!HiveArchive.SafePath(version.File))
                throw new HiveException($"the index of {package.Id} names an unsafe file: `{version.File}`");
            string path = Path.Combine(root, FolderOf(package), version.File);
            return File.Exists(path) ? File.ReadAllBytes(path) : throw new HiveException($"the registry lists {package.Id} {version.Version} but does not have its file");
        }

        public override void Publish(PackageReference package, HiveIndexVersion version, byte[] file, string? publicKey)
        {
            string folder = Path.Combine(root, FolderOf(package));
            var index = Add(Index(package), package, version, publicKey);
            string target = Path.Combine(folder, version.File);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, file);
            Save(package, index);
        }

        private void Save(PackageReference package, HiveIndex index)
        {
            string path = Path.Combine(root, FolderOf(package), "index.json");
            File.WriteAllBytes(path + ".partial", index.ToBytes());
            File.Move(path + ".partial", path, overwrite: true);
        }

        public override HiveSearch Search(string text, int limit)
        {
            if (!Directory.Exists(root))
                throw new HiveException($"{root} is not a folder");
            string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var found = new List<HiveFound>();
            foreach (string author in Directory.EnumerateDirectories(root))
            {
                foreach (string name in Directory.EnumerateDirectories(author))
                {
                    if (PackageReference.Parse($"{Path.GetFileName(author)}/{Path.GetFileName(name)}") is not { Version: null } package || Index(package) is not { } index)
                        continue;
                    var newest = index.Newest();
                    if (words.All(w => index.Package.Contains(w, StringComparison.OrdinalIgnoreCase) || newest?.Description?.Contains(w, StringComparison.OrdinalIgnoreCase) == true))
                        found.Add(new HiveFound(index.Package, newest?.Version, newest?.Description));
                }
            }
            // Those named like it first.
            var ordered = found.OrderBy(f => words.All(w => f.Package.Contains(w, StringComparison.OrdinalIgnoreCase)) ? 0 : 1).ThenBy(f => f.Package, StringComparer.OrdinalIgnoreCase);
            return new HiveSearch([.. ordered.Take(limit)], found.Count);
        }

        public override void SetYanked(PackageReference package, string version, bool yanked)
        {
            var index = Index(package) ?? throw new HiveException($"{root} has no {package.Id}");
            int at = index.Versions.FindIndex(v => v.Version == version);
            if (at < 0)
                throw new HiveException($"{package.Id} has no version {version} in {root}");
            index.Versions[at] = index.Versions[at] with { Yanked = yanked };
            Save(package, index);
        }
    }

    /// <summary>
    /// A registry on the web: the same files over HTTPS (plain HTTP only to this machine). Publishing sends the package with
    /// <c>PUT Author/Name/version</c> and a token (see <see cref="TokenFor"/>); the registry checks it and updates the index.
    /// </summary>
    public sealed class HiveHttpProvider : HiveProvider
    {
        public const string TokenVariable = "HIVE_TOKEN";

        /// <summary>The variable that holds the token of one registry: <c>HIVE_TOKEN_</c> and its host in upper case, <c>.</c> and <c>-</c> as <c>_</c>.</summary>
        public static string TokenVariableFor(Uri registry) =>
            TokenVariable + "_" + registry.Host.ToUpperInvariant().Replace('.', '_').Replace('-', '_');

        /// <summary>
        /// The token that may be sent to <paramref name="registry"/>: the one in its own variable
        /// (<see cref="TokenVariableFor"/>), else <c>HIVE_TOKEN</c> when the registry is one this machine is configured
        /// with (<paramref name="trusted"/>: <c>larva config hive.provider</c>, or Hive's own registry); null otherwise. A
        /// project's <c>.queen</c> names the registries it publishes to, so <c>HIVE_TOKEN</c> must not follow whatever
        /// address a project gives.
        /// </summary>
        public static string? TokenFor(Uri registry, IEnumerable<string> trusted, Func<string, string?> environment)
        {
            if (environment(TokenVariableFor(registry)) is { Length: > 0 } own)
                return own;
            if (environment(TokenVariable) is not { Length: > 0 } shared)
                return null;
            foreach (var address in trusted)
            {
                string text = address.Trim();
                if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || text.StartsWith('.') || Path.IsPathRooted(text))
                    continue;
                if (!text.Contains("://", StringComparison.Ordinal))
                    text = "https://" + text;
                if (Uri.TryCreate(text, UriKind.Absolute, out var configured) && configured.Scheme == registry.Scheme
                    && string.Equals(configured.Host, registry.Host, StringComparison.OrdinalIgnoreCase) && configured.Port == registry.Port)
                    return shared;
            }
            return null;
        }

        private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(2) };
        private readonly Uri root;

        public HiveHttpProvider(Uri root)
        {
            if (root.Scheme != Uri.UriSchemeHttps && !root.IsLoopback)
                throw new HiveException($"`{root}`: registries are reached over https (plain http only on this machine)");
            this.root = root;
        }

        public override string Address => root.ToString();

        public override HiveIndex? Index(PackageReference package)
        {
            using var response = Get(new Uri(root, $"{FolderOf(package)}/index.json"));
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return null;
            return HiveIndex.Parse(Body(response, 16 * 1024 * 1024), package.Id);
        }

        public override byte[] Download(PackageReference package, HiveIndexVersion version)
        {
            if (!HiveArchive.SafePath(version.File))
                throw new HiveException($"the index of {package.Id} names an unsafe file: `{version.File}`");
            using var response = Get(new Uri(root, $"{FolderOf(package)}/{version.File}"));
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                throw new HiveException($"the registry lists {package.Id} {version.Version} but does not have its file");
            return Body(response, HiveArchive.MaxUnpacked);
        }

        public override void Publish(PackageReference package, HiveIndexVersion version, byte[] file, string? publicKey)
        {
            string token = Token();
            using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(root, $"{FolderOf(package)}/{version.Version}"))
            {
                Content = new ByteArrayContent(file),
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            if (publicKey is not null)
                request.Headers.Add("Hive-Public-Key", publicKey);
            request.Headers.Add("Hive-Sha256", version.Sha256);
            using var response = Send(request);
            if (!response.IsSuccessStatusCode)
                throw new HiveException($"{root} refused the package: {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        /// <summary>The token publishing (and withdrawing) is done with; what to set when there is none.</summary>
        private string Token() => TokenFor(root, HiveSettings.Defaults(), Environment.GetEnvironmentVariable)
            ?? throw new HiveException($"publishing to {root} needs your token in {TokenVariableFor(root)} " +
                $"({TokenVariable} alone is sent only to the registries this machine is configured with: `larva config hive.provider`)");

        public override HiveSearch Search(string text, int limit)
        {
            using var response = Get(new Uri(root, $"search?q={Uri.EscapeDataString(text)}&take={limit}"));
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                throw new HiveException($"{Address} cannot be searched (a registry made of files has no search)");
            try
            {
                var found = JsonSerializer.Deserialize<HiveSearch>(Body(response, 16 * 1024 * 1024), HiveManifest.Json);
                if (found?.Packages is null || found.Packages.Any(p => p?.Package is null || PackageReference.Parse(p.Package) is not { Version: null }
                    || p.Version is not null && SemanticVersion.Parse(p.Version) is null))
                {
                    throw new HiveException($"what {Address} found is not valid");
                }
                return found;
            }
            catch (JsonException e)
            {
                throw new HiveException($"what {Address} found is not valid: {e.Message}");
            }
        }

        public override void SetYanked(PackageReference package, string version, bool yanked)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, $"{FolderOf(package)}/{version}/{(yanked ? "yank" : "unyank")}"));
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token());
            using var response = Send(request);
            if (!response.IsSuccessStatusCode)
                throw new HiveException($"{package.Id} {version}: {(int)response.StatusCode} {response.ReasonPhrase}");
        }

        private static HttpResponseMessage Get(Uri address) => Send(new HttpRequestMessage(HttpMethod.Get, address));

        private static HttpResponseMessage Send(HttpRequestMessage request)
        {
            try
            {
                var response = Client.Send(request, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.NotFound)
                    throw new HiveException($"{request.RequestUri}: {(int)response.StatusCode} {response.ReasonPhrase}");
                return response;
            }
            catch (HttpRequestException e)
            {
                throw new HiveException($"cannot reach {request.RequestUri?.Host}: {e.Message}");
            }
            catch (TaskCanceledException)
            {
                throw new HiveException($"{request.RequestUri?.Host} did not answer in time");
            }
        }

        private static byte[] Body(HttpResponseMessage response, long limit)
        {
            if (response.Content.Headers.ContentLength > limit)
                throw new HiveException("the registry sent more than a package can be");
            using var input = response.Content.ReadAsStream();
            var output = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                if (output.Length + read > limit)
                    throw new HiveException("the registry sent more than a package can be");
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }
    }
}
