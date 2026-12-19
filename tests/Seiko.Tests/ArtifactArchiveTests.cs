using System.Buffers.Binary;
using System.Formats.Tar;
using System.Globalization;
using System.Text;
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
                        ArchiveFormat = ArtifactFormat.Tar,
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
                        ArchiveFormat = ArtifactFormat.Tar,
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var artifactPath = ArtifactPath(fixture, "*.tar");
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
    public void Add_RejectsASymlinkInATarOriginFile()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var path = fixture.WriteOrigin(
            "hello",
            "1.0.0",
            "hello.txt",
            "hi",
            archiveFormat: ArtifactFormat.Tar
        );
        var full = Path.Combine(fixture.Root, path);
        File.WriteAllBytes(full, WithTarEntry(full, SymlinkEntry("link", "hello.txt")));

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Add(fixture.Root, Rel(fixture, full), storeRoot: fixture.StoreDirectory)
        );

        Assert.Equal("io", error.Code);
        Assert.Contains("unsupported tar entry", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("hello.txt")]
    [InlineData("sei.json")]
    public void Sync_RejectsAZipWithUnsupportedCompression(string entryName)
    {
        using var fixture = new Fixture();
        fixture.AddSei(
            "hello",
            new VersionFixture
            {
                Version = "1.0.0",
                Artifacts =
                [
                    new ArtifactFixture { Files = { ["hello.txt"] = "hello" } },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var artifactPath = ArtifactPath(fixture, "*.zip");
        var bytes = SetZipCompressionMethod(File.ReadAllBytes(artifactPath), entryName, 12);
        ReplaceArtifact(fixture, "hello", "*.zip", bytes);

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);
        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Contains(result.Findings, finding => finding.Code == "artifact-format");
        Assert.Equal("io", error.Code);
        Assert.Contains("unsupported zip entry", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sync_RejectsATarWithTooManyMetadataBlocks()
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
                        ArchiveFormat = ArtifactFormat.Tar,
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var header = RawTarHeader("meta", (byte)'g', 0);
        var bytes = new byte[(ArchiveLimits.MaxEntries + 1) * 512 + 1024];
        for (var index = 0; index <= ArchiveLimits.MaxEntries; index++)
        {
            header.CopyTo(bytes, index * 512);
        }

        ReplaceArtifact(fixture, "hello", "*.tar", bytes);

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);
        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Contains(result.Findings, finding => finding.Code == "artifact-budget");
        Assert.Equal("checksum", error.Code);
    }

    [Fact]
    public void Verify_CheckArtifactsRejectsATruncatedTarManifest()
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
                        ArchiveFormat = ArtifactFormat.Tar,
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64");
        var artifactPath = ArtifactPath(fixture, "*.tar");
        ReplaceArtifact(
            fixture,
            "hello",
            "*.tar",
            TruncatedTarManifest(artifactPath)
        );

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);

        Assert.Contains(
            result.Findings,
            finding =>
                finding.Code == "artifact-read"
                && finding.Message.Contains("truncated tar entry", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void Add_RejectsATruncatedTarManifest()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var path = fixture.WriteOrigin(
            "hello",
            "1.0.0",
            "hello.txt",
            "hi",
            archiveFormat: ArtifactFormat.Tar
        );
        var full = Path.Combine(fixture.Root, path);
        File.WriteAllBytes(full, TruncatedTarManifest(full));

        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Add(fixture.Root, Rel(fixture, full), storeRoot: fixture.StoreDirectory)
        );

        Assert.Equal("io", error.Code);
        Assert.Contains("truncated tar entry", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Add_RejectsAnOriginArtifactOverTheInputLimit()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var path = fixture.WriteOrigin(
            "hello",
            "1.0.0",
            "hello.txt",
            "hi",
            archiveFormat: ArtifactFormat.Tar
        );
        var full = Path.Combine(fixture.Root, path);
        using (var stream = new FileStream(full, FileMode.Open, FileAccess.Write, FileShare.None))
        {
            stream.SetLength(ArchiveLimits.MaxTotalBytes + 1);
        }

        var preview = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Add(
                fixture.Root,
                Rel(fixture, full),
                storeRoot: fixture.StoreDirectory,
                dryRun: true
            )
        );
        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Add(fixture.Root, Rel(fixture, full), storeRoot: fixture.StoreDirectory)
        );

        Assert.Equal("checksum", preview.Code);
        Assert.Equal("checksum", error.Code);
        Assert.Contains("larger than", preview.Message, StringComparison.Ordinal);
        Assert.Contains("larger than", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Add_DryRunAcceptsAZipOriginWithUnsupportedPayloadCompression()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var path = fixture.WriteOrigin("hello", "1.0.0", "hello.txt", "hi");
        var full = Path.Combine(fixture.Root, path);
        File.WriteAllBytes(
            full,
            SetZipCompressionMethod(File.ReadAllBytes(full), "hello.txt", 12)
        );

        new SeikoClient().Add(
            fixture.Root,
            Rel(fixture, full),
            storeRoot: fixture.StoreDirectory,
            dryRun: true
        );
    }

    [Fact]
    public void Sync_RejectsATarWithOversizeMetadataBlock()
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
                        ArchiveFormat = ArtifactFormat.Tar,
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        ReplaceArtifact(
            fixture,
            "hello",
            "*.tar",
            RawTarHeader("pax", (byte)'x', ArchiveLimits.MaxEntryBytes + 1)
        );

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);
        var error = Assert.Throws<SeikoException>(() =>
            new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory)
        );

        Assert.Contains(result.Findings, finding => finding.Code == "artifact-budget");
        Assert.Equal("checksum", error.Code);
    }

    [Fact]
    public void Sync_InstallsATarWithPAXGlobalHeader()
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
                        ArchiveFormat = ArtifactFormat.Tar,
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var tar = WithTarEntry(
            ArtifactPath(fixture, "*.tar"),
            new PaxGlobalExtendedAttributesTarEntry(
                [new KeyValuePair<string, string>("comment", "global")]
            )
        );
        ReplaceArtifact(fixture, "hello", "*.tar", tar);

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Empty(result.Findings);
        Assert.Equal("hello", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void Sync_InstallsATarWithPaxSizeOverride()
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
                        ArchiveFormat = ArtifactFormat.Tar,
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var manifest = ReadTarEntries(ArtifactPath(fixture, "*.tar"))
            .Single(entry => entry.Name == "sei.json");
        var content = new string('a', 1000);
        ReplaceArtifact(
            fixture,
            "hello",
            "*.tar",
            TarWithPaxSizeOverride(manifest.Data, "hello.txt", Encoding.UTF8.GetBytes(content))
        );

        var result = IndexVerifier.Verify(fixture.SourceDirectory, checkArtifacts: true);
        new SeikoClient().Sync(fixture.Root, fixture.StoreDirectory);

        Assert.Empty(result.Findings);
        Assert.Equal(content, File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
    }

    [Fact]
    public void Add_AcceptsATarWithPaxSizeOverride()
    {
        using var fixture = new Fixture();
        fixture.WriteConfig("win-x64");
        var path = fixture.WriteOrigin(
            "hello",
            "1.0.0",
            "hello.txt",
            "hi",
            archiveFormat: ArtifactFormat.Tar
        );
        var full = Path.Combine(fixture.Root, path);
        var manifest = ReadTarEntries(full).Single(entry => entry.Name == "sei.json");
        var content = new string('a', 1000);
        File.WriteAllBytes(
            full,
            TarWithPaxSizeOverride(manifest.Data, "hello.txt", Encoding.UTF8.GetBytes(content))
        );

        new SeikoClient().Add(fixture.Root, Rel(fixture, full), storeRoot: fixture.StoreDirectory);

        Assert.Equal(content, File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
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
                        ArchiveFormat = ArtifactFormat.Tar,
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
                        ArchiveFormat = ArtifactFormat.Tar,
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var tar = WithTarEntry(
            ArtifactPath(fixture, "*.tar"),
            SymlinkEntry("link", "hello.txt")
        );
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
                        ArchiveFormat = ArtifactFormat.Tar,
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var artifactPath = ArtifactPath(fixture, "*.tar");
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
            archiveFormat: ArtifactFormat.Tar
        );

        new SeikoClient().Add(fixture.Root, Rel(fixture, path), storeRoot: fixture.StoreDirectory);

        Assert.Equal("hi", File.ReadAllText(Path.Combine(fixture.Root, "hello.txt")));
        Assert.Equal(
            "origin",
            Assert.Single(new SeikoClient().ReadLock(fixture.Root)!.Sei).Source
        );
    }

    [Theory]
    [InlineData(ArtifactFormat.Tar, "zip")]
    [InlineData(ArtifactFormat.Zip, "tar")]
    public void Sync_DetectsTheArchiveFormatFromItsBytes(
        ArtifactFormat format,
        string extension
    )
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
        var original = ArtifactPath(fixture, "*." + format.Extension());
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
                        ArchiveFormat = ArtifactFormat.Tar,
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
                        ArchiveFormat = ArtifactFormat.Tar,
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
                        ArchiveFormat = ArtifactFormat.Tar,
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64");
        var tar = WithTarEntry(
            ArtifactPath(fixture, "*.tar"),
            SymlinkEntry("link", "hello.txt")
        );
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
                        ArchiveFormat = ArtifactFormat.Tar,
                        Files = { ["hello.txt"] = "hello" },
                    },
                ],
            }
        );
        fixture.WriteConfig("win-x64", new SpecFixture("hello", "[1.0.0]"));
        var artifactPath = ArtifactPath(fixture, "*.tar");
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
                        ArchiveFormat = ArtifactFormat.Tar,
                        Files = { ["tar.txt"] = "tar" },
                    },
                    new ArtifactFixture
                    {
                        Rid = "linux-x64",
                        ArchiveFormat = ArtifactFormat.Zip,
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
    [InlineData(ArtifactFormat.TarDeflate)]
    [InlineData(ArtifactFormat.TarZlib)]
    [InlineData(ArtifactFormat.TarGZip)]
    [InlineData(ArtifactFormat.TarBrotli)]
    public void Sync_InstallsCompressedTarArtifact(ArtifactFormat format)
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
    [InlineData(ArtifactFormat.TarDeflate)]
    [InlineData(ArtifactFormat.TarZlib)]
    [InlineData(ArtifactFormat.TarGZip)]
    [InlineData(ArtifactFormat.TarBrotli)]
    public void Add_AcceptsACompressedTarOriginFile(ArtifactFormat format)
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
    [InlineData(ArtifactFormat.TarDeflate)]
    [InlineData(ArtifactFormat.TarZlib)]
    [InlineData(ArtifactFormat.TarGZip)]
    [InlineData(ArtifactFormat.TarBrotli)]
    public void Sync_RejectsATruncatedCompressedTar(ArtifactFormat format)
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
        var artifactPath = ArtifactPath(fixture, "*." + format.Extension());
        var bytes = File.ReadAllBytes(artifactPath);
        ReplaceArtifact(fixture, "hello", "*." + format.Extension(), bytes[..(bytes.Length / 2)]);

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

    private static string ArtifactPath(Fixture fixture, string pattern) =>
        Assert.Single(
            Directory.GetFiles(Path.Combine(fixture.SourceDirectory, "artifacts"), pattern)
        );

    private static TarEntry SymlinkEntry(string name, string target) =>
        new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = target };

    private static byte[] WithTarEntry(string path, TarEntry entry)
    {
        var original = ReadTarEntries(path);
        return BuildTar(writer =>
        {
            writer.WriteEntry(entry);
            foreach (var (name, data) in original)
            {
                WriteTarFile(writer, name, data);
            }
        });
    }

    private static byte[] TruncatedTarManifest(string path)
    {
        var manifest = ReadTarEntries(path).Single(entry => entry.Name == "sei.json");
        var truncated = new byte[512 + manifest.Data.Length];
        RawTarHeader("sei.json", (byte)'0', manifest.Data.Length + 4)
            .CopyTo(truncated, 0);
        manifest.Data.CopyTo(truncated, 512);
        return truncated;
    }

    private static byte[] TarWithPaxSizeOverride(byte[] manifest, string name, byte[] data)
    {
        using var buffer = new MemoryStream();
        WriteRawTarEntry(buffer, "sei.json", (byte)'0', manifest);
        var records = PaxRecords(
            ("comment", "pax override"),
            ("size", data.Length.ToString(CultureInfo.InvariantCulture))
        );
        WriteRawTarEntry(buffer, "PaxHeaders/" + name, (byte)'x', records);
        WriteRawTarEntry(
            buffer,
            name,
            (byte)'0',
            data,
            headerSize: 0,
            paddedSize: data.Length
        );
        buffer.Write(new byte[1024]);
        return buffer.ToArray();
    }

    private static byte[] PaxRecords(params (string Key, string Value)[] records)
    {
        using var buffer = new MemoryStream();
        foreach (var (key, value) in records)
        {
            var body = $"{key}={value}\n";
            var length = body.Length + 2;
            while (true)
            {
                var candidate =
                    length.ToString(CultureInfo.InvariantCulture).Length + 1 + body.Length;
                if (candidate == length)
                {
                    break;
                }

                length = candidate;
            }

            buffer.Write(Encoding.ASCII.GetBytes($"{length} {body}"));
        }

        return buffer.ToArray();
    }

    private static void WriteRawTarEntry(
        Stream output,
        string name,
        byte typeFlag,
        byte[] data,
        long? headerSize = null,
        long? paddedSize = null
    )
    {
        output.Write(RawTarHeader(name, typeFlag, headerSize ?? data.Length));
        output.Write(data);
        var size = paddedSize ?? data.Length;
        output.Write(new byte[(int)((512 - size % 512) % 512)]);
    }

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
        var entries = new List<(string Name, byte[] Data)>();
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

    private static byte[] SetZipCompressionMethod(byte[] zip, string entryName, ushort method)
    {
        var name = Encoding.UTF8.GetBytes(entryName);
        var output = (byte[])zip.Clone();
        for (var index = 0; index + 30 <= output.Length; index++)
        {
            if (
                output[index] == 0x50
                && output[index + 1] == 0x4B
                && output[index + 2] == 0x03
                && output[index + 3] == 0x04
            )
            {
                var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(index + 26));
                if (
                    index + 30 + nameLength <= output.Length
                    && output.AsSpan(index + 30, nameLength).SequenceEqual(name)
                )
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(index + 8), method);
                }
            }
            else if (
                output[index] == 0x50
                && output[index + 1] == 0x4B
                && output[index + 2] == 0x01
                && output[index + 3] == 0x02
            )
            {
                var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(index + 28));
                if (
                    index + 46 + nameLength <= output.Length
                    && output.AsSpan(index + 46, nameLength).SequenceEqual(name)
                )
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(index + 10), method);
                }
            }
        }

        return output;
    }

    private static byte[] RawTarHeader(string name, byte typeFlag, long size)
    {
        var header = new byte[512];
        Encoding.ASCII.GetBytes(name).CopyTo(header, 0);
        Encoding.ASCII.GetBytes("0000644\0").CopyTo(header, 100);
        Encoding.ASCII.GetBytes("0000000\0").CopyTo(header, 108);
        Encoding.ASCII.GetBytes("0000000\0").CopyTo(header, 116);
        Encoding.ASCII.GetBytes(Convert.ToString(size, 8).PadLeft(11, '0') + "\0")
            .CopyTo(header, 124);
        Encoding.ASCII.GetBytes("00000000000\0").CopyTo(header, 136);
        for (var index = 148; index < 156; index++)
        {
            header[index] = (byte)' ';
        }

        header[156] = typeFlag;
        Encoding.ASCII.GetBytes("ustar\0").CopyTo(header, 257);
        Encoding.ASCII.GetBytes("00").CopyTo(header, 263);
        long sum = 0;
        foreach (var value in header)
        {
            sum += value;
        }

        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ")
            .CopyTo(header, 148);
        return header;
    }

    private static void ReplaceArtifact(Fixture fixture, string name, string pattern, byte[] bytes)
    {
        var path = ArtifactPath(fixture, pattern);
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
