(function () {
    "use strict";

    function field(form, name) {
        return form?.elements?.namedItem(name) ?? null;
    }

    function hasUnsavedDeliverable(form) {
        if (!form) return false;
        return (field(form, "Deliverable.File")?.files?.length ?? 0) > 0
            || Boolean(field(form, "Deliverable.LinkUrl")?.value?.trim())
            || Boolean(field(form, "Deliverable.Notes")?.value?.trim());
    }

    function initializeTaskWorkflow(doc) {
        const dialog = doc.querySelector("[data-task-workflow-dialog]");
        const dialogForm = dialog?.querySelector("[data-workflow-dialog-form]");
        const title = dialog?.querySelector("[data-workflow-dialog-title]");
        const taskLabel = dialog?.querySelector("[data-workflow-dialog-task]");
        const message = dialog?.querySelector("[data-workflow-dialog-message]");
        const revisionFields = dialog?.querySelector("[data-workflow-revision-fields]");
        const notes = dialog?.querySelector("[data-workflow-revision-notes]");
        const dialogError = dialog?.querySelector("[data-workflow-dialog-error]");
        const confirmButton = dialog?.querySelector("[data-workflow-dialog-confirm]");
        const cancelButton = dialog?.querySelector("[data-workflow-dialog-cancel]");
        let canShowDialog = Boolean(dialogForm && title && taskLabel && message && revisionFields
            && notes && dialogError && confirmButton && cancelButton && typeof dialog.showModal === "function");
        let pending = null;
        const revisionDrafts = new WeakMap();
        const approvedSubmissions = new WeakMap();

        function setConfirmed(form, value) {
            const confirmed = field(form, "confirmed");
            if (confirmed) confirmed.value = String(value);
        }
        function statusMessage(form, text) {
            const target = doc.getElementById(form.dataset.statusErrorId);
            if (target) {
                target.textContent = text;
                target.hidden = text.length === 0;
            }
        }
        function draftBlocksStatus(form) {
            const dirty = hasUnsavedDeliverable(doc.getElementById(form.dataset.uploadFormId));
            statusMessage(form, dirty
                ? "Submit this work first. Save your selected file, link or notes before changing the task status."
                : "");
            return dirty;
        }
        function cancelPending(closeDialog = true) {
            if (pending) {
                if (pending.kind === "return") revisionDrafts.set(pending.form, notes.value);
                setConfirmed(pending.form, false);
                approvedSubmissions.delete(pending.form);
                pending = null;
            }
            if (closeDialog && dialog?.open) dialog.close();
        }
        function openConfirmation(form, kind) {
            cancelPending();
            pending = { form, kind };
            const isRevision = kind === "return";
            title.textContent = isRevision ? "Return for revision?" : "Send task for review?";
            taskLabel.textContent = form.dataset.taskTitle || "Task";
            message.textContent = isRevision
                ? "This returns the task to In progress so its assignees can submit revised work. Add notes if you want to explain what needs to change."
                : "This changes the status for all assignees. Make sure everyone's work is saved. Further submissions pause until the leader returns the task for revision.";
            revisionFields.hidden = !isRevision;
            notes.disabled = !isRevision;
            notes.value = isRevision ? revisionDrafts.get(form) ?? field(form, "revisionNotes")?.value ?? "" : "";
            dialogError.textContent = "";
            confirmButton.textContent = isRevision ? "Return for revision" : "Send for review";
            try {
                dialog.showModal();
                (isRevision ? notes : confirmButton).focus();
            } catch {
                // Unsupported dialogs still use the server's confirmation page.
                pending = null;
                canShowDialog = false;
                setConfirmed(form, false);
                form.requestSubmit();
            }
        }

        for (const form of doc.querySelectorAll("[data-task-workflow-status], [data-task-workflow-return]")) {
            if (form.dataset.workflowReady === "true") continue;
            form.dataset.workflowReady = "true";
            const kind = form.hasAttribute("data-task-workflow-status") ? "status" : "return";
            const status = field(form, "status");
            if (kind === "status" && form.dataset.hasSubmittedWork === "true" && status) {
                for (const option of status.options) {
                    if (option.value === "NotStarted") option.disabled = true;
                }
                if (status.value === "NotStarted") status.value = "InProgress";
            }
            status?.addEventListener("change", () => {
                setConfirmed(form, false);
                approvedSubmissions.delete(form);
                statusMessage(form, "");
            });
            form.addEventListener("submit", event => {
                const approval = approvedSubmissions.get(form);
                approvedSubmissions.delete(form);
                if (approval && approval.kind === kind
                    && (kind === "status" ? status?.value === "ForReview" && !draftBlocksStatus(form)
                        : field(form, "approve")?.value === "false" && field(form, "revisionNotes")?.value === approval.notes)) {
                    // requestSubmit() below has no submitter: no per-button URL,
                    // action, or approve-value override can alter this decision.
                    setConfirmed(form, true);
                    return;
                }
                setConfirmed(form, false);
                if (kind === "status") {
                    if (draftBlocksStatus(form)) {
                        event.preventDefault();
                        return;
                    }
                    if (status?.value === "NotStarted" && form.dataset.hasSubmittedWork === "true") {
                        event.preventDefault();
                        status.value = "InProgress";
                        statusMessage(form, "Not started is unavailable because this task already has submitted work.");
                        return;
                    }
                    if (status?.value !== "ForReview") return;
                }
                // Without JavaScript/dialog support, confirmed remains false and
                // the controller renders an explicit confirmation page.
                if (!canShowDialog || typeof form.requestSubmit !== "function") return;
                event.preventDefault();
                openConfirmation(form, kind);
            }, { capture: true });
        }

        if (canShowDialog && dialog.dataset.workflowReady !== "true") {
            dialog.dataset.workflowReady = "true";
            cancelButton.addEventListener("click", () => cancelPending());
            dialog.addEventListener("cancel", event => {
                event.preventDefault();
                cancelPending();
            });
            dialog.addEventListener("close", () => {
                if (!dialog.open) cancelPending(false);
            });
            dialogForm.addEventListener("submit", event => {
                event.preventDefault();
                if (!pending) return;
                const { form, kind } = pending;
                if (kind === "status") {
                    if (draftBlocksStatus(form)) {
                        cancelPending();
                        field(form, "status")?.focus();
                        return;
                    }
                    if (field(form, "status")?.value !== "ForReview") {
                        cancelPending();
                        statusMessage(form, "The status selection changed. Select For review again to confirm.");
                        return;
                    }
                } else {
                    const maximum = notes.maxLength > 0 ? notes.maxLength : 1000;
                    if (notes.value.length > maximum) {
                        dialogError.textContent = `Revision notes must be ${maximum} characters or fewer.`;
                        notes.focus();
                        return;
                    }
                    if (typeof dialogForm.reportValidity === "function" && !dialogForm.reportValidity()) return;
                    revisionDrafts.set(form, notes.value);
                    // Return and Approve have separate forms and fixed values.
                    field(form, "approve").value = "false";
                    field(form, "revisionNotes").value = notes.value;
                }
                approvedSubmissions.set(form, { kind, notes: kind === "return" ? notes.value : "" });
                pending = null;
                setConfirmed(form, true);
                dialog.close();
                form.requestSubmit();
            });
        }
    }

    if (typeof module !== "undefined" && module.exports) {
        module.exports = { hasUnsavedDeliverable, initializeTaskWorkflow };
    }
    if (typeof document !== "undefined") initializeTaskWorkflow(document);
})();
