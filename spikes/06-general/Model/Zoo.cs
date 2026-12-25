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
    /// <summary>Counts the animals and names the first one.</summary>
    public (int Count, string? First) Summary() => (_animals.Count, _animals.FirstOrDefault()?.Name);
}
