namespace ScoringCorpus.OptionsBagAsFields.Before;

public sealed class ExportSettings
{
    public string Path { get; init; } = "";
    public int Limit { get; init; }
    public int Offset { get; init; }
    public string Format { get; init; } = "csv";
    public string Separator { get; init; } = ",";
    public string Header { get; init; } = "";
}

public sealed class Exporter
{
    public string Export(ExportSettings settings)
        => $"{settings.Path}:{settings.Offset}+{settings.Limit}.{settings.Format}{settings.Separator}{settings.Header}";
}
