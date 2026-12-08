namespace CallPipeline.Core;

public static class Pipeline
{
    public const string Transcribe = "transcribe";
    public const string Mask = "mask";
    public const string Extract = "extract";
    public const string Crm = "crm";
    public const string Done = "done";

    private static readonly string[] Order = [Transcribe, Mask, Extract, Crm];

    public static IReadOnlyList<string> Steps => Order;

    public static string NextAfter(string step)
    {
        var index = Array.IndexOf(Order, step);
        if (index < 0)
            throw new ArgumentException($"Unknown pipeline step '{step}'.", nameof(step));
        return index == Order.Length - 1 ? Done : Order[index + 1];
    }
}
