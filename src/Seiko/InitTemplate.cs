namespace Seiko;

public static class InitTemplate
{
    public const string OfficialSourceId = "official";
    public const string OfficialIndex =
        "https://raw.githubusercontent.com/Hosihikari/SeiIndex/main/index.json";

    public static string Write(string root, bool dryRun = false)
    {
        var path = Path.Combine(root, "seiko.conf");
        if (File.Exists(path))
        {
            throw new SeikoException($"{path} already exists", "io");
        }

        if (dryRun)
        {
            return path;
        }

        Directory.CreateDirectory(root);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, Create() + "\n");
            File.Move(temporary, path, overwrite: false);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch (IOException) { }
        }

        return path;
    }

    public static string Create() => $$"""
# Seiko install root
schemaVersion = {{SeikoConfig.CurrentSchemaVersion}}

# Default source; remove or replace it to use a self-hosted or other index.
sources = [
  { id = "{{OfficialSourceId}}", index = "{{OfficialIndex}}" }
]

# rid = "win-x64"
sei = []
""";
}
