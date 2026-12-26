namespace Rowles.NativeABI.Example.Zoo.Model;

public static class Feeding
{
    public static int Duration(int portions = 3) =>
#if ZOO_NEXT
        checked((int)((long)portions * 60));
#else
        checked(portions * 60);
#endif

    public static void Divide(ref int food, int animals, out int remainder)
    {
        remainder = food % animals;
        food /= animals;
        if (animals < 0) throw new ArgumentOutOfRangeException(nameof(animals));
    }

    public static T Apply<T>(T value, Func<T, T> convert) => convert(value);

    public static async Task<int> CountAsync(int amount, CancellationToken cancel)
    {
        await Task.Delay(20, cancel);
        return amount >= 0 ? amount : throw new ArgumentOutOfRangeException(nameof(amount));
    }
}
