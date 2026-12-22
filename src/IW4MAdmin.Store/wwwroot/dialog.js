// The server renders the plugin dialog already open, so it works without this. This makes it modal, and takes the plugin
// out of the address when it's closed so that reloading doesn't open it again.
const makeModal = () => {
    const dialog = document.querySelector('dialog[open]:not(:modal)');
    if (dialog) {
        dialog.removeAttribute('open');
        dialog.showModal();
    }
};

document.addEventListener('close', () => {
    const url = new URL(location.href);
    url.searchParams.delete('plugin');
    history.replaceState(history.state, '', url);
}, true); // it doesn't bubble

Blazor.addEventListener('enhancedload', makeModal);
makeModal();
