let worker;

export function search(word) {
    worker ??= new Worker(new URL('./catalogue-worker.js', import.meta.url), { type: 'module' });
    return new Promise((resolve, reject) => {
        const timer = setTimeout(() => fail('Catalogue timed out'), 60000);
        function fail(message) {
            clearTimeout(timer);
            closeCatalogue();
            reject(new Error(message));
        }
        worker.onerror = event => fail(event.message);
        worker.onmessage = ({ data }) => {
            clearTimeout(timer);
            if (data.error) fail(data.error);
            else resolve(data.titles);
        };
        worker.postMessage(word);
    });
}

export function closeCatalogue() {
    worker?.terminate();
    worker = undefined;
}
