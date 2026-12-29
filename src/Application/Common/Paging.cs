namespace Application.Common;

public static class Paging
{
    // Bound OFFSET scans as well as integer arithmetic for untrusted page numbers.
    public const int MaxPage = 10_000;

    public static int NormalizePage(int page) => Math.Clamp(page, 1, MaxPage);

    public static int Offset(int page, int pageSize)
    {
        if (pageSize is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        return (NormalizePage(page) - 1) * pageSize;
    }
}
