namespace Rowles.NativeABI.Example.Zoo.Model;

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
