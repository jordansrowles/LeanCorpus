if (args is ["--crash-host", string root])
{
    var (host, address) = await OrchardSearchTestHost.StartIsolatedAsync(root);
    Console.WriteLine($"CRASH_HOST {address}");
    await host.WaitForShutdownAsync();
    return;
}

var app = OrchardSearchTestHost.Build(args);
await app.RunAsync();

public partial class Program;
