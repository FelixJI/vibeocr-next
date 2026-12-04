using System.Text;
using System.Text.Json;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Migration;
using Xunit;

namespace VibeOCR.Platform.Tests;

public sealed class ProfileMigrationClientTests
{
    [Fact]
    public void MigrateUnversionedAddsSchemaVersionAndBackup()
    {
        PortableLayout layout = CreateLayout(out string root);
        string path = layout.ConfigFile;
        File.WriteAllText(path, "{\"preload_pipelines\":[\"OCR\"],\"hotkey\":\"Ctrl+Alt+Q\"}");
        byte[] original = File.ReadAllBytes(path);
        try
        {
            MigrationResult result = ProfileMigrationClient.MigrateConfig(layout);

            Assert.Equal("migrated", result.Status);
            var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(path));
            Assert.Equal(ProfileMigrationClient.CurrentSchemaVersion, data!["schema_version"].GetInt32());
            Assert.Equal("Ctrl+Alt+Q", data!["hotkey"].GetString());
            Assert.True(File.Exists(result.BackupPath));
            Assert.Equal(
                Path.Combine(
                    Path.GetDirectoryName(path)!,
                    "app_settings.pre-migrate-schema-v0-to-v1.json.bak"),
                result.BackupPath);
            Assert.Equal(original, File.ReadAllBytes(result.BackupPath!));
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SecondRunIsAlreadyMigrated()
    {
        PortableLayout layout = CreateLayout(out string root);
        string path = layout.ConfigFile;
        File.WriteAllText(path, "{\"x\":1}");
        try
        {
            ProfileMigrationClient.MigrateConfig(layout);
            byte[] snapshot = File.ReadAllBytes(path);

            MigrationResult second = ProfileMigrationClient.MigrateConfig(layout);

            Assert.Equal("already_migrated", second.Status);
            Assert.Equal(snapshot, File.ReadAllBytes(path));
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MissingFileIsSkipped()
    {
        PortableLayout layout = CreateLayout(out string root);
        try
        {
            MigrationResult result = ProfileMigrationClient.MigrateConfig(layout);
            Assert.Equal("skipped", result.Status);
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NewerSchemaIsSkipped()
    {
        PortableLayout layout = CreateLayout(out string root);
        string path = layout.ConfigFile;
        File.WriteAllText(path, "{\"schema_version\":99}");
        try
        {
            MigrationResult result = ProfileMigrationClient.MigrateConfig(layout);
            Assert.Equal("skipped", result.Status);
            Assert.Contains("newer", result.Message);
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("utf-8", false, "FF")]
    [InlineData("utf-8", true, "FF")]
    [InlineData("utf-16", true, "00D8")]
    public void InvalidEncodedTextIsSkippedBeforeWriting(string name, bool bom, string invalidBytes)
    {
        PortableLayout layout = CreateLayout(out string root);
        try
        {
            Encoding encoding = Encoding.GetEncoding(name);
            byte[] original = [
                .. (bom ? encoding.GetPreamble() : Array.Empty<byte>()),
                .. encoding.GetBytes("{\"label\":\""),
                .. Convert.FromHexString(invalidBytes),
                .. encoding.GetBytes("\"}"),
            ];
            File.WriteAllBytes(layout.ConfigFile, original);

            MigrationResult result = ProfileMigrationClient.MigrateConfig(layout);

            Assert.Equal("skipped", result.Status);
            Assert.Equal("invalid text encoding", result.Message);
            Assert.Null(result.BackupPath);
            Assert.Equal(original, File.ReadAllBytes(layout.ConfigFile));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(layout.ConfigFile)!, "*.bak"));
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MigratesBomEncodedUnicodeWithALiteralReplacementCharacter()
    {
        PortableLayout layout = CreateLayout(out string root);
        try
        {
            const string label = "中文\uFFFD";
            File.WriteAllText(layout.ConfigFile, "{\"label\":\"" + label + "\"}", Encoding.Unicode);

            MigrationResult result = ProfileMigrationClient.MigrateConfig(layout);

            Assert.Equal("migrated", result.Status);
            using var document = JsonDocument.Parse(File.ReadAllBytes(layout.ConfigFile));
            Assert.Equal(label, document.RootElement.GetProperty("label").GetString());
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CorruptJsonIsSkippedWithoutWriting()
    {
        PortableLayout layout = CreateLayout(out string root);
        string path = layout.ConfigFile;
        File.WriteAllText(path, "{ broken");
        try
        {
            MigrationResult result = ProfileMigrationClient.MigrateConfig(layout);
            Assert.Equal("skipped", result.Status);
            Assert.Equal("{ broken", File.ReadAllText(path));
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NonNumericSchemaUsesTheVersionZeroBackupName()
    {
        PortableLayout layout = CreateLayout(out string root);
        string path = layout.ConfigFile;
        File.WriteAllText(path, "{\"schema_version\":\"legacy\",\"hotkey\":\"Ctrl+Alt+Q\"}");
        try
        {
            MigrationResult result = ProfileMigrationClient.MigrateConfig(layout);

            Assert.Equal("migrated", result.Status);
            Assert.Equal(
                Path.Combine(
                    Path.GetDirectoryName(path)!,
                    "app_settings.pre-migrate-schema-v0-to-v1.json.bak"),
                result.BackupPath);
            Assert.True(File.Exists(result.BackupPath));
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReadFailureReportsItsCauseWithoutChangingTheConfig()
    {
        string root = Path.Combine(Path.GetTempPath(), $"vibeocr-migrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        PortableLayout layout = PortableLayout.Resolve(
            Path.Combine(root, "VibeOCR.Next.exe"),
            "production");
        string path = layout.ConfigFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string original = "{\"hotkey\":\"Ctrl+Alt+Q\"}";
        File.WriteAllText(path, original);
        try
        {
            using var locked = new FileStream(
                path,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None);

            MigrationResult result = ProfileMigrationClient.MigrateConfig(layout);

            Assert.Equal("skipped", result.Status);
            Assert.StartsWith("cannot read: ", result.Message);
            locked.Position = 0;
            using var reader = new StreamReader(locked, leaveOpen: true);
            Assert.Equal(original, reader.ReadToEnd());
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
        }
    }

    private static PortableLayout CreateLayout(out string root)
    {
        root = Path.Combine(Path.GetTempPath(), $"vibeocr-migrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        PortableLayout layout = PortableLayout.Resolve(
            Path.Combine(root, "VibeOCR.Next.exe"),
            "production");
        layout.EnsurePortableState();
        return layout;
    }
}
