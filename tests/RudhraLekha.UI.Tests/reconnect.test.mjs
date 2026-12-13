import assert from 'node:assert/strict';
import { test } from 'node:test';
import { browserModule } from './browserModule.mjs';

test('disconnect the active circuit before leaving, keeping canceled navigation connected', async t => {
    globalThis.window = new EventTarget();
    globalThis.document = { getElementById: () => new EventTarget() };
    t.after(() => {
        delete globalThis.window;
        delete globalThis.document;
    });

    // The script loads before the interactive circuit has finished starting.
    await browserModule('RudhraLekha.Web/Components/Layout/ReconnectModal.razor.js');
    const disconnect = t.mock.fn();
    window.Blazor = { disconnect };
    const canceled = new Event('beforeunload', { cancelable: true });
    canceled.preventDefault();
    window.dispatchEvent(canceled);
    assert.equal(disconnect.mock.callCount(), 0);

    window.dispatchEvent(new Event('beforeunload'));
    assert.equal(disconnect.mock.callCount(), 1);
});
