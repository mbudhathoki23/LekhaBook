import assert from 'node:assert/strict';
import { test } from 'node:test';
import { browserModule } from './browserModule.mjs';

const { saveText, saveJson } = await browserModule('RudhraLekha.UI/wwwroot/js/download.js');

function browser(t, failClick = false) {
    const state = { events: [] };
    const url = 'blob:download';
    t.mock.method(URL, 'createObjectURL', file => {
        state.file = file;
        return url;
    });
    t.mock.method(URL, 'revokeObjectURL', value => {
        assert.equal(value, url);
        state.events.push('released');
    });
    t.mock.method(globalThis, 'setTimeout', (action, delay) => {
        assert.ok(delay > 0);
        state.release = action;
    });
    const anchor = {
        click() {
            assert.equal(this.href, url);
            state.name = this.download;
            state.events.push('clicked');
            if (failClick) throw new Error('Download unavailable');
        },
        remove() { state.events.push('removed'); }
    };
    globalThis.document = {
        createElement(tag) {
            assert.equal(tag, 'a');
            return anchor;
        },
        body: {
            appendChild(element) {
                assert.equal(element, anchor);
                state.events.push('attached');
            }
        }
    };
    t.after(() => { delete globalThis.document; });
    return state;
}

const csv = '\u0928\u093e\u092e,\u0930\u0915\u092e\n\u0930\u093e\u092e,250.00';
const json = JSON.stringify({ title: csv });
for (const [filename, save, input, expected, type] of [
    ['day-book.csv', saveText, csv, '\uFEFF' + csv, 'text/csv;charset=utf-8'],
    ['books.json', saveJson, json, json, 'application/json;charset=utf-8']
]) {
    test(filename + ' preserves its bytes, MIME type and filename', async t => {
        const state = browser(t);
        save(filename, input);
        assert.equal(state.name, filename);
        assert.equal(state.file.type, type);
        assert.deepEqual(Buffer.from(await state.file.arrayBuffer()), Buffer.from(expected));
        assert.deepEqual(state.events, ['attached', 'clicked', 'removed']);
        state.release();
        assert.equal(state.events.at(-1), 'released');
    });
}

test('a failed click removes the link and releases the temporary URL', t => {
    const state = browser(t, true);
    assert.throws(() => saveJson('books.json', json), /Download unavailable/);
    assert.equal(state.events.at(-1), 'removed');
    state.release();
    assert.equal(state.events.at(-1), 'released');
});
