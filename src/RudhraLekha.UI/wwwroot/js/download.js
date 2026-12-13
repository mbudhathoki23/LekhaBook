// Saves text as a file from the page. The byte-order mark makes Excel read Nepali and other scripts correctly.
export function saveText(fileName, text) {
    save(fileName, new Blob(['\uFEFF', text], { type: 'text/csv;charset=utf-8' }));
}

export function saveJson(fileName, json) {
    save(fileName, new Blob([json], { type: 'application/json;charset=utf-8' }));
}

function save(fileName, blob) {
    const link = document.createElement('a');
    const url = URL.createObjectURL(blob);
    try {
        link.href = url;
        link.download = fileName;
        document.body.appendChild(link);
        link.click();
    } finally {
        link.remove();
        // Give the browser time to start reading the file before releasing its URL.
        setTimeout(() => URL.revokeObjectURL(url), 10000);
    }
}
