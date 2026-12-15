// Import the runtime statically: dotnet.js treats a worker that already has a message
// handler as a runtime thread and would then wait indefinitely for its assets.
import { dotnet } from './_framework/dotnet.js';

const catalogue = (async () => {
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
