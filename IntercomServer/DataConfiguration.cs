namespace IntercomServer;

/// <summary>The data volume.</summary>
internal class DataConfiguration
{
    /// <summary>
    /// The folder the server keeps its data in (<c>DATA_DIR</c>): the ChatGPT bridge's memories,
    /// the ambient tracks under <c>ambient/</c>, the app releases under <c>updates/</c>, and the
    /// settings set over MQTT in <c>settings.json</c>.
    /// </summary>
    public string Directory { get; init; } = "data";
}
