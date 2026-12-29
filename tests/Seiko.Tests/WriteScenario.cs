using System.Security.Cryptography;

namespace Seiko.Tests;

// One fixture rich enough to preview every mutating tool: two generations, a
// pending update, an installable extra sei, two sources, an orphan store
// entry, doctor leftovers, and a stale catalog.
internal sealed class WriteScenario : IDisposable
{
    private WriteScenario(
        Fixture fixture,
        string freshRoot,
        string partial,
        string staging,
        string catalog
    )
    {
        Fixture = fixture;
        FreshRoot = freshRoot;
        Partial = partial;
        Staging = staging;
        Catalog = catalog;
    }

    public Fixture Fixture { get; }
    public string FreshRoot { get; }
    public string Partial { get; }
    public string Staging { get; }
    public string Catalog { get; }

    public static WriteScenario Create()
    {
        var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "one" } }],
            }
        );
        fixture.AddSei(
            "extra",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["extra.txt"] = "extra" } }],
            }
        );
        var index = Path.Combine(fixture.SourceDirectory, "index.json").Replace('\\', '/');
        fixture.WriteSourcesConfig(
            [Fixture.SourceBlock("first", index), Fixture.SourceBlock("second", index)],
            "win-x64",
            new SpecFixture("hello", "*")
        );
        var client = new SeikoClient();
        client.Sync(fixture.Root, fixture.StoreDirectory);
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "2.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "two" } }],
            }
        );
        client.Update(fixture.Root, "hello", storeRoot: fixture.StoreDirectory);
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "3.0.0",
                Artifacts = [new ArtifactFixture { Files = { ["hello.txt"] = "three" } }],
            }
        );

        var orphan = Path.Combine(fixture.StoreDirectory, new string('e', 64));
        Directory.CreateDirectory(orphan);
        File.WriteAllText(Path.Combine(orphan, "junk.bin"), "junk");

        var partial = Path.Combine(fixture.StoreDirectory, ".partial", "demo.part");
        Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
        File.WriteAllText(partial, "resume-me");

        var staging = Path.Combine(
            fixture.StoreDirectory,
            new string('d', 64) + ".tmp-" + new string('c', 32)
        );
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "part.bin"), "stage");

        var catalog = Path.Combine(fixture.SourceDirectory, "catalog.json");
        File.WriteAllText(catalog, "sentinel-catalog");

        return new WriteScenario(
            fixture,
            Path.Combine(fixture.Root, "fresh-root"),
            partial,
            staging,
            catalog
        );
    }

    // Real payload/state writes are in scope; persistent internal process
    // locks are shared by successive real runs and deliberately ignored here.
    public string Signature() => Signature(Fixture.Root, Fixture.StoreDirectory);

    public static string Signature(string root, string store)
    {
        var storeRelative = Path.GetRelativePath(root, store).Replace('\\', '/');
        var lockDirectory = storeRelative + "/.locks";
        var entries = new List<string>();
        foreach (
            var path in Directory
                .EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal)
        )
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (
                relative == ".seiko/install.lock"
                || relative == lockDirectory
                || relative.StartsWith(lockDirectory + "/", StringComparison.Ordinal)
            )
            {
                continue;
            }

            string value;
            if (Directory.Exists(path))
            {
                value = "dir";
            }
            else
            {
                try
                {
                    value = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
                }
                catch (IOException)
                {
                    value = "locked";
                }
            }

            entries.Add(relative + "=" + value);
        }

        return string.Join("\n", entries);
    }

    public void Dispose() => Fixture.Dispose();
}
