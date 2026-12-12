namespace Application.Bottles;

public sealed class BottleOptions
{
    public int ExpireDays { get; set; } = 90;
    public int MaxPickupCount { get; set; } = 100;
}
