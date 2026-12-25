namespace Zoo;

/// <summary>What an animal eats. Values follow declaration order on purpose.</summary>
public enum Diet { Plants, Meat, Both }

[Flags] public enum Traits { None = 0, Flies = 1, Swims = 2, Bites = 4 }

public sealed class CageLockedException(string message) : Exception(message);

/// <summary>An animal.</summary>
public sealed class Animal(string name, Diet diet)
{
    public string Name { get; } = name;
    public Diet Diet { get; set; } = diet;
    public Traits Traits { get; set; }
    public void Release() => throw new CageLockedException($"The cage of {Name} is locked.");
}

public sealed class Park
{
    private readonly List<Animal> _animals = [];
    public void Add(Animal animal) => _animals.Add(animal);
    public IReadOnlyList<Animal> Eating(Diet diet) => _animals.Where(a => a.Diet == diet).ToList();
    /// <summary>Gets the oldest animal. Animals cannot be disposed, so nobody has to decide who owns the handle.</summary>
    public Animal? Oldest => _animals.FirstOrDefault();
    /// <summary>Counts the animals and names the first one.</summary>
    public (int Count, string? First) Summary() => (_animals.Count, _animals.FirstOrDefault()?.Name);
}

public sealed class Box<T>(T value)
{
    public T Value => value;
}

public sealed class Ticket : IDisposable
{
    public bool Closed { get; private set; }
    public Ticket Alias() => this;
    public IReadOnlyList<Ticket> Tickets => [this];
    public Ticket Fresh => new();
    public void Dispose() => Closed = true;
}

public static class Feeding
{
    public static int Duration(int portions = 3) => checked(portions * 60);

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
