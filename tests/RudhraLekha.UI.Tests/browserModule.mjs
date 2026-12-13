import { readFile } from 'node:fs/promises';

// Import the shipped Blazor module as ES code without a package manifest or a DOM dependency.
export async function browserModule(path) {
    const script = await readFile(new URL('../../src/' + path, import.meta.url));
    return import('data:text/javascript;base64,' + script.toString('base64'));
}
