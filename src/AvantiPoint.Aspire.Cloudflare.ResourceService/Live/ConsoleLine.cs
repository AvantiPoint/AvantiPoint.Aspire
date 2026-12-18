namespace AvantiPoint.Aspire.Cloudflare.ResourceService.Live;

public sealed record ConsoleLine(string Content, bool IsError, DateTimeOffset Timestamp)
{
    public int Sequence { get; init; }
}
