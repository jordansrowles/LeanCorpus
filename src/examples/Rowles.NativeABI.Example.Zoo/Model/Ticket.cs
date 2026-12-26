namespace Rowles.NativeABI.Example.Zoo.Model;

public sealed class Ticket : IDisposable
{
    public bool Closed { get; private set; }
    public Ticket Alias() => this;
    public IReadOnlyList<Ticket> Tickets => [this];
    public Ticket Fresh => new();
    public void Dispose() => Closed = true;
}
