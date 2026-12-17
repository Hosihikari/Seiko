using System.Formats.Tar;
using System.Text.Json;
using Xunit;

namespace Seiko.Tests;

public sealed class ArtifactArchiveTests
{
    [Fact]
    public void Sync_InstallsATarArtifact()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        ArchiveFormat = "tar",
                        Files = { ["hello.txt"] = "hello", ["nested/data.txt"] = "data" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));

        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal("data", File.ReadAllText(Path.Combine(fixture.Root, "nested", "data.txt")));
    }

    [Fact]
    public void Sync_InstallsATarWithDirectoryEntriesAndAnEmptyFile()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        ArchiveFormat = "tar",
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var artifactPath = Assert.Single(
            Directory.GetFiles(Path.Combine(fixture.SourceDirectory, "artifacts"), "*.tar")
        );
        var original = ReadTarEntries(artifactPath);
        var tar = BuildTar(writer =>
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "nested/"));
            writer.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "nested/"));
            WriteTarFile(writer, "nested/empty.txt", []);
            foreach (var (name, data) in original)
            {
                WriteTarFile(writer, name, data);
            }
        });
        ReplaceArtifact(fixture, "hello", "*.tar", tar);

        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        var empty = Path.Combine(fixture.Root, "nested", "empty.txt");
        Assert.True(File.Exists(empty));
        Assert.Equal(0, new FileInfo(empty).Length);
    }

    [Fact]
    public void Sync_RejectsATarSlipEntry()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        ArchiveFormat = "tar",
                        Files = { ["hello.txt"] = "hello", ["../escape.txt"] = "evil" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Equal("io", error.Code);
        Assert.Contains("slip", error.Message, StringComparison.Ordinal);
        Assert.False(
            File.Exists(Path.Combine(Path.GetDirectoryName(fixture.Root)!, "escape.txt"))
        );
        Assert.False(File.Exists(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void Sync_RejectsASymlinkInATar()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        ArchiveFormat = "tar",
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var artifactPath = Assert.Single(
            Directory.GetFiles(Path.Combine(fixture.SourceDirectory, "artifacts"), "*.tar")
        );
        var original = ReadTarEntries(artifactPath);
        var tar = BuildTar(writer =>
        {
            writer.WriteEntry(
                new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "hello.txt" }
            );
            foreach (var (name, data) in original)
            {
                WriteTarFile(writer, name, data);
            }
        });
        ReplaceArtifact(fixture, "hello", "*.tar", tar);

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Equal("io", error.Code);
        Assert.Contains("unsupported tar entry", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sync_RejectsATruncatedTar()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        ArchiveFormat = "tar",
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var artifactPath = Assert.Single(
            Directory.GetFiles(Path.Combine(fixture.SourceDirectory, "artifacts"), "*.tar")
        );
        var bytes = File.ReadAllBytes(artifactPath);
        ReplaceArtifact(fixture, "hello", "*.tar", bytes[..(bytes.Length / 3)]);

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Equal("io", error.Code);
    }

    [Fact]
    public void Add_AcceptsATarOriginFile()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var path = fixture.WriteOrigin(
            "hello",
            "1.0.0",
            "hello.txt",
            "hi",
            archiveFormat: "tar"
        );

        new SeikoClient().Add(fixture.Root, Rel(fixture, path), storeRoot: fixture.StoreDirectory);

        Assert.Equal("hi", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal(
            "origin",
            Assert.Single(new SeikoClient().ReadLock(fixture.Root)!.Sei).Source
        );
    }

    [Theory]
    [InlineData("tar", "zip")]
    [InlineData("zip", "tar")]
    public void Sync_DetectsTheArchiveFormatFromItsBytes(string format, string extension)
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        ArchiveFormat = format,
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var artifacts = Path.Combine(fixture.SourceDirectory, "artifacts");
        var original = Assert.Single(Directory.GetFiles(artifacts, "*." + format));
        var renamed = Path.ChangeExtension(original, extension);
        File.Move(original, renamed);
        PointArtifactUrl(fixture, "hello", "artifacts/" + Path.GetFileName(renamed));

        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void Verify_CheckArtifactsAcceptsATarArtifact()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        ArchiveFormat = "tar",
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64");

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);

        Assert.Empty(result.Findings);
        Assert.Equal(1, result.CheckedArtifacts);
    }

    [Fact]
    public void Verify_CheckArtifactsRejectsATarSlipEntry()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        ArchiveFormat = "tar",
                        Files = { ["hello.txt"] = "hello", ["../escape.txt"] = "evil" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64");

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);

        Assert.Contains(result.Findings, finding => finding.Code == "artifact-path");
    }

    [Fact]
    public void Verify_CheckArtifactsRejectsASymlinkInATar()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        ArchiveFormat = "tar",
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64");
        var artifactPath = Assert.Single(
            Directory.GetFiles(Path.Combine(fixture.SourceDirectory, "artifacts"), "*.tar")
        );
        var original = ReadTarEntries(artifactPath);
        var tar = BuildTar(writer =>
        {
            writer.WriteEntry(
                new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "hello.txt" }
            );
            foreach (var (name, data) in original)
            {
                WriteTarFile(writer, name, data);
            }
        });
        ReplaceArtifact(fixture, "hello", "*.tar", tar);

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);

        Assert.Contains(result.Findings, finding => finding.Code == "artifact-format");
    }

    [Fact]
    public void Verify_CheckArtifactsReadsATarManifestAfterOtherEntries()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        ArchiveFormat = "tar",
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var artifactPath = Assert.Single(
            Directory.GetFiles(Path.Combine(fixture.SourceDirectory, "artifacts"), "*.tar")
        );
        var original = ReadTarEntries(artifactPath);
        var manifest = original.Single(entry => entry.Name == "sei.json");
        var tar = BuildTar(writer =>
        {
            WriteTarFile(writer, "hello.txt", "hello"u8.ToArray());
            WriteTarFile(writer, "other.txt", "other"u8.ToArray());
            WriteTarFile(writer, manifest.Name, manifest.Data);
        });
        ReplaceArtifact(fixture, "hello", "*.tar", tar);

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Empty(result.Findings);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void Verify_AcceptsTarAndZipArtifactsInTheSameIndex()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        ArchiveFormat = "tar",
                        Files = { ["tar.txt"] = "tar" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        ArchiveFormat = "zip",
                        Files = { ["zip.txt"] = "zip" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Empty(result.Findings);
        Assert.Equal(2, result.CheckedArtifacts);
        Assert.Equal("tar", File.ReadAllText(Path.Combine(fixture.Root, "tar.txt")));
    }

    [Theory]
    [InlineData("tar.deflate")]
    [InlineData("tar.zlib")]
    [InlineData("tar.gz")]
    [InlineData("tar.brotli")]
    public void Sync_InstallsCompressedTarArtifact(string format)
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        ArchiveFormat = format,
                        Files = { ["hello.txt"] = "hello", ["nested/data.txt"] = "data" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Empty(result.Findings);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal(
            "data",
            File.ReadAllText(Path.Combine(fixture.Root, "nested", "data.txt"))
        );
    }

    [Theory]
    [InlineData("tar.deflate")]
    [InlineData("tar.zlib")]
    [InlineData("tar.gz")]
    [InlineData("tar.brotli")]
    public void Add_AcceptsACompressedTarOriginFile(string format)
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var path = fixture.WriteOrigin(
            "hello",
            "1.0.0",
            "hello.txt",
            "hi",
            archiveFormat: format
        );

        new SeikoClient().Add(fixture.Root, Rel(fixture, path), storeRoot: fixture.StoreDirectory);

        Assert.Equal("hi", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Theory]
    [InlineData("tar.deflate")]
    [InlineData("tar.zlib")]
    [InlineData("tar.gz")]
    [InlineData("tar.brotli")]
    public void Sync_RejectsATruncatedCompressedTar(string format)
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        ArchiveFormat = format,
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var artifactPath = Assert.Single(
            Directory.GetFiles(Path.Combine(fixture.SourceDirectory, "artifacts"), "*." + format)
        );
        var bytes = File.ReadAllBytes(artifactPath);
        ReplaceArtifact(fixture, "hello", "*." + format, bytes[..(bytes.Length / 2)]);

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);
        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.NotEmpty(result.Findings);
        Assert.Equal("io", error.Code);
    }

    [Fact]
    public void Sync_InstallsADeflate64ZipArtifact()
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture
                    {
                        Rid = "win-x64",
                        Files = { ["data.txt"] = new string('a', 4096) },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        ReplaceArtifact(fixture, "hello", "*.zip", Convert.FromBase64String(Deflate64Zip));

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Empty(result.Findings);
        Assert.Equal(
            new string('a', 4096),
            File.ReadAllText(Path.Combine(fixture.Root, "data.txt"))
        );
    }

    private const string Deflate64Zip =
        "UEsDBBUAAAAJAD2JkF1z3JmcHQAAAAAQAAAIAAAAZGF0YS50eHTlwYEAAAAAgCDW/SUGqeLxeDwej8fj8Xg8Ho+nGVBLAwQVAAAACQA9iZBdhi19DpsAAAA4AQAACAAAAHNlaS5qc29udc49DsIwDAXgvaeoMkNVpIqBUzCxIIYocVVLaRySlB+h3h0nSLQdMvqz5fc+VV2LoAYY5QV8QLLiVHe7pFaOwIMYwBgSmR7/E3Fo2qb9qQYHVoNVCIFX11tW58HDfcKAcc3kIn+Q5gz8a2FFtjeo4oqkj9hLFVlSSxaPOkU/0e5fxy6Hl+KLBYoVtiUWNPJNE5fgeKIoGOdqrr5QSwECPwAVAAAACQA9iZBdc9yZnB0AAAAAEAAACAAkAAAAAAAAACAAAAAAAAAAZGF0YS50eHQKACAAAAAAAAEAGAAaonA4PY3dAQAAAAAAAAAAAAAAAAAAAABQSwECPwAVAAAACQA9iZBdhi19DpsAAAA4AQAACAAkAAAAAAAAACAAAABDAAAAc2VpLmpzb24KACAAAAAAAAEAGAB8OB44PY3dAQAAAAAAAAAAAAAAAAAAAABQSwUGAAAAAAIAAgC0AAAABAEAAAAA";

    private static string Rel(Fixture fixture, string relative) =>
        Path.GetRelativePath(Directory.GetCurrentDirectory(), Path.Combine(fixture.Root, relative));

    private static byte[] BuildTar(Action<TarWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new TarWriter(buffer, leaveOpen: true))
        {
            write(writer);
        }

        return buffer.ToArray();
    }

    private static void WriteTarFile(TarWriter writer, string name, byte[] data)
    {
        writer.WriteEntry(
            new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = new MemoryStream(data),
            }
        );
    }

    private static List<(string Name, byte[] Data)> ReadTarEntries(string path)
    {
        var entries = new List<(string, byte[])>();
        using var stream = File.OpenRead(path);
        using var reader = new TarReader(stream);
        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            var data = Array.Empty<byte>();
            if (entry.DataStream is { } dataStream)
            {
                using var buffer = new MemoryStream();
                dataStream.CopyTo(buffer);
                data = buffer.ToArray();
            }

            entries.Add((entry.Name, data));
        }

        return entries;
    }

    private static void ReplaceArtifact(Fixture fixture, string name, string pattern, byte[] bytes)
    {
        var path = Assert.Single(
            Directory.GetFiles(Path.Combine(fixture.SourceDirectory, "artifacts"), pattern)
        );
        File.WriteAllBytes(path, bytes);
        var index = ReadSei(fixture, name);
        var source = index.Versions[0].Artifacts[0].Source;
        source.Sha256 = Hashing.Sha256File(path);
        source.Size = new FileInfo(path).Length;
        WriteSei(fixture, name, index);
    }

    private static void PointArtifactUrl(Fixture fixture, string name, string url)
    {
        var index = ReadSei(fixture, name);
        index.Versions[0].Artifacts[0].Source.Url = url;
        WriteSei(fixture, name, index);
    }

    private static SeiIndex ReadSei(Fixture fixture, string name) =>
        JsonSerializer.Deserialize(
            File.ReadAllBytes(
                Path.Combine(fixture.SourceDirectory, "sei", name + ".json")
            ),
            SeikoJsonContext.Default.SeiIndex
        )!;

    private static void WriteSei(Fixture fixture, string name, SeiIndex index)
    {
        File.WriteAllBytes(
            Path.Combine(fixture.SourceDirectory, "sei", name + ".json"),
            JsonSerializer.SerializeToUtf8Bytes(index, SeikoJsonContext.Default.SeiIndex)
        );
        fixture.RefreshCatalog();
    }
}
