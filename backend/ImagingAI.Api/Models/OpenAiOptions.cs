namespace ImagingAI.Api.Models;

internal sealed class OpenAiOptions
{
    public const string SectionName = "OpenAi";

    public bool Enabled { get; set; }
    public string? Model { get; set; }
    public int TimeoutSeconds { get; set; } = 60;
    public string InputMode { get; set; } = "combined";
}
