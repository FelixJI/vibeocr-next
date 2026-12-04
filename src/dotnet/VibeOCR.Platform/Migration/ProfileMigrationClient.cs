using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VibeOCR.Platform.Bootstrap;

namespace VibeOCR.Platform.Migration;

/// <summary>
/// Idempotent profile/config migrator mirroring the Python
/// <c>vibeocr.migration.profile_migrator</c>. Adds <c>schema_version</c> to
/// <c>app_settings.json</c>, writes a schema-labelled backup, and replaces atomically.
/// A second run is a no-op.
/// </summary>
public static class ProfileMigrationClient
{
  public const int CurrentSchemaVersion = 1;

  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    WriteIndented = true,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  public static MigrationResult MigrateConfig(PortableLayout layout)
  {
    ArgumentNullException.ThrowIfNull(layout);
    string configPath = layout.ConfigFile;
    var path = new FileInfo(configPath);
    if (!path.Exists)
    {
      return new MigrationResult("skipped", configPath, null, CurrentSchemaVersion, "file not found");
    }

    string text;
    try
    {
      // Automatic BOM detection selects a new decoder. Choose the strict fallback
      // after detection so legacy UTF-16/32 profiles get the same protection as UTF-8.
      using FileStream stream = File.OpenRead(path.FullName);
      using var detector = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
      _ = detector.Peek();
      var encoding = (Encoding)detector.CurrentEncoding.Clone();
      encoding.DecoderFallback = DecoderFallback.ExceptionFallback;
      stream.Position = 0;
      using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: false);
      text = reader.ReadToEnd();
    }
    catch (DecoderFallbackException)
    {
      return new MigrationResult("skipped", configPath, null, CurrentSchemaVersion, "invalid text encoding");
    }
    catch (Exception error) when (
        error is IOException or UnauthorizedAccessException or NotSupportedException)
    {
      return new MigrationResult(
          "skipped",
          configPath,
          null,
          CurrentSchemaVersion,
          $"cannot read: {error.Message}");
    }

    Dictionary<string, object?> data;
    try
    {
      data = JsonSerializer.Deserialize<Dictionary<string, object?>>(text, JsonOptions)
          ?? throw new JsonException("null root");
    }
    catch (JsonException)
    {
      return new MigrationResult("skipped", configPath, null, CurrentSchemaVersion, "not a JSON object");
    }

    int sourceSchemaVersion = 0;
    if (data.TryGetValue("schema_version", out object? existing))
    {
      int version = existing switch
      {
        JsonElement e when e.ValueKind == JsonValueKind.Number => e.GetInt32(),
        int i => i,
        _ => -1,
      };
      sourceSchemaVersion = Math.Max(version, 0);
      if (version == CurrentSchemaVersion)
      {
        return new MigrationResult("already_migrated", configPath, null, CurrentSchemaVersion, string.Empty);
      }
      if (version > CurrentSchemaVersion)
      {
        return new MigrationResult("skipped", configPath, null, CurrentSchemaVersion,
            $"schema_version {version} is newer than migrator");
      }
    }

    string backupPath;
    try
    {
      backupPath = WriteSchemaBackup(layout, path, sourceSchemaVersion);
    }
    catch (Exception error)
    {
      return new MigrationResult(
          "skipped",
          configPath,
          null,
          CurrentSchemaVersion,
          $"backup failed: {error.Message}");
    }
    data["schema_version"] = CurrentSchemaVersion;
    try
    {
      AtomicWrite(layout, path, data);
    }
    catch (Exception error)
    {
      return new MigrationResult("skipped", configPath, backupPath, CurrentSchemaVersion, $"write failed: {error.Message}");
    }
    return new MigrationResult("migrated", configPath, backupPath, CurrentSchemaVersion, string.Empty);
  }

  private static string WriteSchemaBackup(
      PortableLayout layout,
      FileInfo path,
      int sourceSchemaVersion)
  {
    byte[] original = File.ReadAllBytes(path.FullName);
    string backup = Path.Combine(
        path.DirectoryName!,
        $"{Path.GetFileNameWithoutExtension(path.Name)}.pre-migrate-schema-v{sourceSchemaVersion}"
            + $"-to-v{CurrentSchemaVersion}{path.Extension}.bak");
    layout.WriteStateFileAtomically(backup, original);
    return backup;
  }

  private static void AtomicWrite(
      PortableLayout layout,
      FileInfo path,
      Dictionary<string, object?> data)
  {
    string payload = JsonSerializer.Serialize(data, JsonOptions);
    layout.WriteStateFileAtomically(path.FullName, payload);
  }
}

public sealed record MigrationResult(
    string Status,
    string Path,
    string? BackupPath,
    int SchemaVersion,
    string Message);
