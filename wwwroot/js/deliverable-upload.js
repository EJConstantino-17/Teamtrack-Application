(function () {
    "use strict";

    function uploadError(file, maximumBytes) {
        if (!file) return "";
        if (file.size <= 0) return "Choose a file that is not empty.";
        return file.size > maximumBytes ? "Choose a file up to 10 MB." : "";
    }

    function initializeDeliverableUploads(doc) {
        for (const input of doc.querySelectorAll("[data-max-upload-bytes]")) {
            const form = input.form;
            if (!form || input.dataset.uploadValidationReady === "true") continue;
            input.dataset.uploadValidationReady = "true";

            // The error belongs to this task's input, never another expanded task.
            const errorId = input.dataset.uploadErrorId || "deliverable-size-error";
            const error = doc.getElementById(errorId);
            const maximumBytes = Number(input.dataset.maxUploadBytes);
            function showError(message) {
                input.setCustomValidity(message);
                input.setAttribute("aria-invalid", String(Boolean(message)));
                if (error) error.textContent = message;
            }
            function validate() {
                const message = uploadError(input.files[0], maximumBytes);
                showError(message);
                return message.length === 0;
            }
            input.addEventListener("change", validate);
            form.addEventListener("reset", () => showError(""));
            form.addEventListener("submit", event => {
                if (!validate()) {
                    event.preventDefault();
                    input.focus();
                }
            }, { capture: true });
        }
    }

    if (typeof module !== "undefined" && module.exports) {
        module.exports = { uploadError, initializeDeliverableUploads };
    }
    if (typeof document !== "undefined") initializeDeliverableUploads(document);
})();
