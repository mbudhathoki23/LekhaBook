import assert from 'node:assert/strict';
import { test } from 'node:test';
import { browserModule } from './browserModule.mjs';

const { attach, detach } = await browserModule('RudhraLekha.UI/wwwroot/js/enterNav.js');

// Run the deferred caret callback after the first input event, as can happen on a busy UI thread.
function amountField(t, initial) {
    const callbacks = [];
    t.mock.method(globalThis, 'setTimeout', action => callbacks.push(action));
    globalThis.HTMLInputElement = class {
        inputMode = 'decimal';
        value = initial;
        selected = false;
        select() { this.selected = true; }
        type(digit) {
            this.value = (this.selected ? '' : this.value) + digit;
            this.selected = false;
        }
    };
    const input = new HTMLInputElement();
    globalThis.document = { activeElement: input };
    const handlers = new Map();
    const root = {
        querySelectorAll: () => [],
        addEventListener: (key, handler) => handlers.set(key, handler),
        removeEventListener: key => handlers.delete(key)
    };

    attach(root, false);
    t.after(() => {
        detach(root);
        delete globalThis.document;
        delete globalThis.HTMLInputElement;
    });
    handlers.get('focusin')({ currentTarget: root, target: input });
    return { input, root, flush: () => callbacks.splice(0).forEach(run => run()) };
}

test('a delayed focus handler cannot erase the first digit of a new amount', t => {
    const { input, flush } = amountField(t, '');
    input.type('1');
    flush();
    input.type('24.75');
    assert.equal(input.value, '124.75');
});

test('typing before the caret settles does not reselect an edited balance', t => {
    const { input, flush } = amountField(t, '12');
    input.value = '124';
    flush();
    input.type('.75');
    assert.equal(input.value, '124.75');
});

test('an unchanged existing amount is still selected for replacement', t => {
    const { input, flush } = amountField(t, '500');
    flush();
    input.type('60');
    assert.equal(input.value, '60');
});

for (const action of ['blur', 'detach']) {
    test('a pending selection is ignored after ' + action, t => {
        const { input, root, flush } = amountField(t, '500');
        if (action === 'blur') document.activeElement = null;
        else detach(root);
        flush();
        assert.equal(input.selected, false);
    });
}
