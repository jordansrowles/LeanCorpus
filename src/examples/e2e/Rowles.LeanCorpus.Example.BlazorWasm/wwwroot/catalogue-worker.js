const catalogue = (async () => {
    const { dotnet } = await import('./_framework/dotnet.js');
    const runtime = await dotnet.create();
    const exports = await runtime.getAssemblyExports(runtime.getConfig().mainAssemblyName);
    const api = exports.Rowles.LeanCorpus.Example.BlazorWasm.Catalogue;
    api.Build();
    return api;
})();

self.onmessage = async event => {
    try {
        const api = await catalogue;
        self.postMessage({ titles: api.Search(event.data) });
    } catch (error) {
        self.postMessage({ error: String(error) });
    }
};
