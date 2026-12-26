namespace Rowles.NativeABI.Example.Zoo.Model;

public sealed class Box<T>(T value)
{
    public T Value => value;
}
