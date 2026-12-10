namespace ScoringCorpus.OptionsBagAsFields.After;

public sealed class ExportSettings
{
    public string Path = "";
    public int Limit;
    public int Offset;
    public string Format = "csv";
    public string Separator = ",";
    public string Header = "";
}

public sealed class Exporter
{
    public string Export(ExportSettings settings)
        => $"{settings.Path}:{settings.Offset}+{settings.Limit}.{settings.Format}{settings.Separator}{settings.Header}";
}
