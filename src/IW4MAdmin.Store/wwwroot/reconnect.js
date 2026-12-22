const modal = document.getElementById('components-reconnect-modal');

modal.addEventListener('components-reconnect-state-changed', async event => {
    const { state } = event.detail;
    modal.classList.toggle('is-failed', state === 'failed' || state === 'rejected');

    if (state === 'hide') {
        modal.close();
    } else if (state === 'rejected') {
        // the server restarted, so there's nothing left to reconnect to
        location.reload();
    } else if (!modal.open) {
        modal.showModal();
    }
});
