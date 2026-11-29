const deliverableFile = document.querySelector("[data-max-upload-bytes]");
const deliverableSizeError = document.getElementById("deliverable-size-error");

function validateDeliverableSize() {
    const file = deliverableFile.files[0];
    const tooLarge = file && file.size > Number(deliverableFile.dataset.maxUploadBytes);
    const message = tooLarge ? "Choose a file up to 10 MB." : "";
    deliverableFile.setCustomValidity(message);
    deliverableSizeError.textContent = message;
    return !tooLarge;
}

deliverableFile.addEventListener("change", validateDeliverableSize);
deliverableFile.form.addEventListener("submit", event => {
    if (!validateDeliverableSize()) {
        event.preventDefault();
        deliverableFile.focus();
    }
}, { capture: true });
