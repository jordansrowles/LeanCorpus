namespace Rowles.NativeABI.Tests.Zoo.Model;

public sealed class Box<T>(T value)
{
    public T Value => value;
}
