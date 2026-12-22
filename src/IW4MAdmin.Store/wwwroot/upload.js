// Saves people from uploading a file that's too big, and shows that an upload is running. The server checks sizes itself.
document.addEventListener('change', ({ target }) => {
    if (target.dataset.maxMegabytes) {
        const isTooBig = target.files[0]?.size > target.dataset.maxMegabytes * 1024 * 1024;
        target.setCustomValidity(isTooBig ? `That file is over the ${target.dataset.maxMegabytes} MB limit.` : '');
        target.reportValidity();
    }
});

document.addEventListener('submit', ({ submitter }) => {
    if (submitter?.dataset.busy) {
        submitter.textContent = submitter.dataset.busy;
        submitter.disabled = true;
    }
});
