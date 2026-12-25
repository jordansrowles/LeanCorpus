namespace Rowles.NativeABI.Example.Zoo.Model;

/// <summary>An animal.</summary>
public sealed class Animal(string name, Diet diet)
{
    public string Name { get; } = name;
    public Diet Diet { get; set; } = diet;
    public Traits Traits { get; set; }
    public void Release() => throw new CageLockedException($"The cage of {Name} is locked.");
}
