namespace TartufoMap.Pipeline;

public sealed class Paths
{
    public string Root { get; }
    public string StaticDir => Path.Combine(Root, "pipeline", "Data", "Static");
    public string RawDir => Path.Combine(StaticDir, "raw");
    public string ComuniFile => Path.Combine(StaticDir, "comuni.json");
    public string SpeciesFile => Path.Combine(StaticDir, "species.json");
    public string KnownAreasFile => Path.Combine(StaticDir, "known_areas.json");
    public string CacheDir => Path.Combine(Root, "pipeline", ".cache");
    public string WebDataDir => Path.Combine(Root, "web", "public", "data");
    public string WebComuniGeoJson => Path.Combine(WebDataDir, "comuni.geojson");

    private Paths(string root) => Root = root;

    /// <summary>Risale le cartelle fino a trovare TartufoMap.slnx.</summary>
    public static Paths Discover(string? explicitRoot)
    {
        if (explicitRoot is not null) return new Paths(Path.GetFullPath(explicitRoot));
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "TartufoMap.slnx")))
                    return new Paths(dir.FullName);
        }
        throw new DirectoryNotFoundException("Cartella del progetto (TartufoMap.slnx) non trovata: usa --root");
    }
}
