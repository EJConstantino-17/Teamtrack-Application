const test = require("node:test");
const assert = require("node:assert/strict");
const { hasUnsavedDeliverable, initializeTaskWorkflow } = require("../../wwwroot/js/task-workflow.js");

class Element {
    constructor(value = "") {
        this.value = value;
        this.dataset = {};
        this.listeners = new Map();
        this.attributes = new Map();
        this.hidden = false;
        this.disabled = false;
        this.textContent = "";
        this.focused = false;
    }
    addEventListener(name, listener) {
        if (!this.listeners.has(name)) this.listeners.set(name, []);
        this.listeners.get(name).push(listener);
    }
    fire(name, details = {}) {
        const event = { defaultPrevented: false, preventDefault() { this.defaultPrevented = true; }, ...details };
        for (const listener of this.listeners.get(name) ?? []) listener(event);
        return event;
    }
    hasAttribute(name) { return this.attributes.has(name); }
    focus() { this.focused = true; }
}
class Form extends Element {
    constructor(fields = {}) {
        super();
        this.fields = fields;
        this.elements = { namedItem: name => this.fields[name] ?? null };
        this.posts = [];
        this.requestCalls = [];
    }
    submitFromUser(submitter = null) {
        const event = this.fire("submit", { submitter });
        if (!event.defaultPrevented) this.posts.push(Object.fromEntries(Object.entries(this.fields).map(([key, input]) => [key, input.value])));
        return event;
    }
    requestSubmit(...args) {
        this.requestCalls.push(args);
        return this.submitFromUser(args[0] ?? null);
    }
    reportValidity() { return true; }
}
function uploadForm() {
    const file = new Element();
    file.files = [];
    return new Form({ "Deliverable.File": file, "Deliverable.LinkUrl": new Element(), "Deliverable.Notes": new Element() });
}
function statusForm(id, upload, hasSubmitted = false) {
    const status = new Element("NotStarted");
    status.options = ["NotStarted", "InProgress", "ForReview"].map(value => ({ value, disabled: false }));
    const form = new Form({ status, confirmed: new Element("false") });
    form.attributes.set("data-task-workflow-status", "");
    form.dataset = { uploadFormId: `upload-${id}`, taskTitle: `Task ${id}`, hasSubmittedWork: String(hasSubmitted), statusErrorId: `status-error-${id}` };
    return form;
}
function returnForm(id) {
    const form = new Form({ approve: new Element("false"), confirmed: new Element("false"), revisionNotes: new Element() });
    form.attributes.set("data-task-workflow-return", "");
    form.dataset = { taskTitle: `Task ${id}` };
    return form;
}
function fixture({ supportsDialog = true, hasSubmitted = false } = {}) {
    const firstUpload = uploadForm();
    const secondUpload = uploadForm();
    const firstStatus = statusForm(1, firstUpload, hasSubmitted);
    const secondStatus = statusForm(2, secondUpload);
    const firstReturn = returnForm(1);
    const secondReturn = returnForm(2);
    const errors = [new Element(), new Element()];
    errors.forEach(error => { error.hidden = true; });
    const dialog = new Element();
    const dialogForm = new Form();
    const title = new Element();
    const task = new Element();
    const message = new Element();
    const revisionFields = new Element();
    const notes = new Element();
    notes.maxLength = 1000;
    const dialogError = new Element();
    const confirm = new Element();
    const cancel = new Element();
    const selectors = new Map([
        ["[data-workflow-dialog-form]", dialogForm], ["[data-workflow-dialog-title]", title],
        ["[data-workflow-dialog-task]", task], ["[data-workflow-dialog-message]", message],
        ["[data-workflow-revision-fields]", revisionFields], ["[data-workflow-revision-notes]", notes],
        ["[data-workflow-dialog-error]", dialogError], ["[data-workflow-dialog-confirm]", confirm],
        ["[data-workflow-dialog-cancel]", cancel]
    ]);
    dialog.querySelector = selector => selectors.get(selector) ?? null;
    dialog.open = false;
    if (supportsDialog) dialog.showModal = () => { dialog.open = true; };
    dialog.close = () => { dialog.open = false; dialog.fire("close"); };
    const nodes = new Map([
        ["upload-1", firstUpload], ["upload-2", secondUpload],
        ["status-error-1", errors[0]], ["status-error-2", errors[1]]
    ]);
    const doc = {
        querySelector: selector => selector === "[data-task-workflow-dialog]" ? dialog : null,
        querySelectorAll: () => [firstStatus, secondStatus, firstReturn, secondReturn],
        getElementById: id => nodes.get(id) ?? null
    };
    initializeTaskWorkflow(doc);
    return { firstUpload, secondUpload, firstStatus, secondStatus, firstReturn, secondReturn, errors,
        dialog, dialogForm, title, task, message, revisionFields, notes, dialogError, confirm, cancel,
        confirmAction: () => dialogForm.fire("submit"), cancelAction: () => cancel.fire("click"),
        escape: () => dialog.fire("cancel") };
}
function chooseReview(form) { form.fields.status.value = "ForReview"; return form.submitFromUser(); }

test("whitespace alone is not a deliverable draft", () => {
    const form = uploadForm();
    form.fields["Deliverable.LinkUrl"].value = "  ";
    form.fields["Deliverable.Notes"].value = "\n ";
    assert.equal(hasUnsavedDeliverable(form), false);
});
test("Not started is disabled after submitted work and stale selection becomes In progress", () => {
    const f = fixture({ hasSubmitted: true });
    assert.equal(f.firstStatus.fields.status.value, "InProgress");
    assert.equal(f.firstStatus.fields.status.options[0].disabled, true);
    assert.equal(f.secondStatus.fields.status.options[0].disabled, false);
});
test("forcing Not started after work is blocked before posting", () => {
    const f = fixture({ hasSubmitted: true });
    f.firstStatus.fields.status.value = "NotStarted";
    f.firstStatus.submitFromUser();
    assert.equal(f.firstStatus.posts.length, 0);
    assert.equal(f.firstStatus.fields.status.value, "InProgress");
    assert.match(f.errors[0].textContent, /already has submitted work/);
});
for (const draft of ["file", "link", "notes"]) {
    test(`an unsaved ${draft} blocks status-only changes without clearing the draft`, () => {
        const f = fixture();
        if (draft === "file") f.firstUpload.fields["Deliverable.File"].files = [{ name: "draft.pdf" }];
        if (draft === "link") f.firstUpload.fields["Deliverable.LinkUrl"].value = "https://example.test/work";
        if (draft === "notes") f.firstUpload.fields["Deliverable.Notes"].value = "Still drafting";
        chooseReview(f.firstStatus);
        assert.equal(f.firstStatus.posts.length, 0);
        assert.equal(f.dialog.open, false);
        assert.match(f.errors[0].textContent, /Submit this work first/);
        assert.equal(hasUnsavedDeliverable(f.firstUpload), true);
    });
}
test("a draft in one task does not block another task's status update", () => {
    const f = fixture();
    f.firstUpload.fields["Deliverable.Notes"].value = "Unfinished";
    f.secondStatus.fields.status.value = "InProgress";
    f.secondStatus.submitFromUser();
    assert.equal(f.secondStatus.posts.length, 1);
    assert.equal(f.firstStatus.posts.length, 0);
    assert.equal(f.firstUpload.fields["Deliverable.Notes"].value, "Unfinished");
});
test("clearing a draft allows For review to open confirmation and clears its inline error", () => {
    const f = fixture();
    f.firstUpload.fields["Deliverable.Notes"].value = "Draft";
    chooseReview(f.firstStatus);
    f.firstUpload.fields["Deliverable.Notes"].value = "";
    chooseReview(f.firstStatus);
    assert.equal(f.dialog.open, true);
    assert.equal(f.errors[0].hidden, true);
    assert.equal(f.firstStatus.posts.length, 0);
});
test("For review does not post until the confirmation form is submitted", () => {
    const f = fixture();
    chooseReview(f.firstStatus);
    assert.equal(f.firstStatus.posts.length, 0);
    assert.equal(f.firstStatus.fields.confirmed.value, "false");
    assert.equal(f.revisionFields.hidden, true);
    f.confirmAction();
    assert.equal(f.dialog.open, false);
    assert.equal(f.firstStatus.posts.length, 1);
    assert.deepEqual(f.firstStatus.posts[0], { status: "ForReview", confirmed: "true" });
    assert.equal(f.secondStatus.posts.length, 0);
});
test("confirmation uses the owning form, without reusing submitter action overrides", () => {
    const f = fixture();
    f.firstStatus.fields.status.value = "ForReview";
    f.firstStatus.submitFromUser({ formAction: "/unexpected", value: "Done" });
    f.confirmAction();
    assert.deepEqual(f.firstStatus.requestCalls, [[]]);
    assert.equal(f.firstStatus.posts[0].status, "ForReview");
});
test("Cancel sends no status request and leaves the selection available", () => {
    const f = fixture();
    chooseReview(f.firstStatus);
    f.cancelAction();
    assert.equal(f.dialog.open, false);
    assert.equal(f.firstStatus.posts.length, 0);
    assert.equal(f.firstStatus.fields.status.value, "ForReview");
    assert.equal(f.firstStatus.fields.confirmed.value, "false");
});
test("Return for revision opens notes and Enter/submit posts those notes only to its task", () => {
    const f = fixture();
    f.secondReturn.submitFromUser();
    assert.equal(f.dialog.open, true);
    assert.equal(f.revisionFields.hidden, false);
    assert.equal(f.notes.focused, true);
    f.notes.value = "Please add the missing tests.\nInclude the edge cases.";
    f.confirmAction();
    assert.equal(f.firstReturn.posts.length, 0);
    assert.deepEqual(f.secondReturn.posts[0], { approve: "false", confirmed: "true", revisionNotes: "Please add the missing tests.\nInclude the edge cases." });
});
test("optional revision notes can be empty", () => {
    const f = fixture();
    f.firstReturn.submitFromUser();
    f.confirmAction();
    assert.equal(f.firstReturn.posts[0].revisionNotes, "");
});
test("Cancel retains a revision draft for that task without changing hidden posted notes", () => {
    const f = fixture();
    f.firstReturn.submitFromUser();
    f.notes.value = "Add references";
    f.cancelAction();
    assert.equal(f.firstReturn.posts.length, 0);
    assert.equal(f.firstReturn.fields.revisionNotes.value, "");
    f.firstReturn.submitFromUser();
    assert.equal(f.notes.value, "Add references");
});
test("Escape retains revision text and sends no request", () => {
    const f = fixture();
    f.firstReturn.submitFromUser();
    f.notes.value = "Revise the figures";
    const event = f.escape();
    assert.equal(event.defaultPrevented, true);
    assert.equal(f.dialog.open, false);
    assert.equal(f.firstReturn.posts.length, 0);
    f.firstReturn.submitFromUser();
    assert.equal(f.notes.value, "Revise the figures");
});
test("switching tasks never leaks revision notes through the shared dialog", () => {
    const f = fixture();
    f.firstReturn.submitFromUser();
    f.notes.value = "Private draft for the first task";
    f.cancelAction();
    f.secondReturn.submitFromUser();
    assert.equal(f.notes.value, "");
    f.notes.value = "Second task notes";
    f.cancelAction();
    chooseReview(f.firstStatus);
    assert.equal(f.notes.value, "");
    assert.equal(f.notes.disabled, true);
    f.cancelAction();
    f.firstReturn.submitFromUser();
    assert.equal(f.notes.value, "Private draft for the first task");
});
test("1000 revision-note characters are accepted", () => {
    const f = fixture();
    f.firstReturn.submitFromUser();
    f.notes.value = "a".repeat(1000);
    f.confirmAction();
    assert.equal(f.firstReturn.posts[0].revisionNotes.length, 1000);
});
test("overlong revision notes remain in the dialog with a message", () => {
    const f = fixture();
    f.firstReturn.submitFromUser();
    f.notes.value = "a".repeat(1001);
    f.confirmAction();
    assert.equal(f.firstReturn.posts.length, 0);
    assert.equal(f.dialog.open, true);
    assert.match(f.dialogError.textContent, /1000 characters/);
    assert.equal(f.notes.value.length, 1001);
});
test("new unsaved work appearing while confirmation is open blocks the status post", () => {
    const f = fixture();
    chooseReview(f.firstStatus);
    f.firstUpload.fields["Deliverable.File"].files = [{ name: "new.pdf" }];
    f.confirmAction();
    assert.equal(f.firstStatus.posts.length, 0);
    assert.equal(f.dialog.open, false);
    assert.match(f.errors[0].textContent, /Submit this work first/);
});
test("changed status selection cannot reuse an earlier review confirmation", () => {
    const f = fixture();
    chooseReview(f.firstStatus);
    f.firstStatus.fields.status.value = "NotStarted";
    f.confirmAction();
    assert.equal(f.firstStatus.posts.length, 0);
    assert.match(f.errors[0].textContent, /selection changed/);
});
test("a previous confirmed value cannot skip a fresh confirmation", () => {
    const f = fixture();
    chooseReview(f.firstStatus);
    f.confirmAction();
    assert.equal(f.firstStatus.posts.length, 1);
    f.firstStatus.submitFromUser();
    assert.equal(f.firstStatus.posts.length, 1);
    assert.equal(f.firstStatus.fields.confirmed.value, "false");
    assert.equal(f.dialog.open, true);
});
test("Return cannot become Approve through a stale hidden value", () => {
    const f = fixture();
    f.firstReturn.submitFromUser();
    f.firstReturn.fields.approve.value = "true";
    f.confirmAction();
    assert.equal(f.firstReturn.posts[0].approve, "false");
});
test("without dialog support the request stays unconfirmed for the server fallback", () => {
    const f = fixture({ supportsDialog: false });
    chooseReview(f.firstStatus);
    assert.deepEqual(f.firstStatus.posts[0], { status: "ForReview", confirmed: "false" });
    f.firstReturn.submitFromUser();
    assert.equal(f.firstReturn.posts[0].confirmed, "false");
});
test("a page without workflow forms or a dialog initializes safely", () => {
    assert.doesNotThrow(() => initializeTaskWorkflow({ querySelector: () => null, querySelectorAll: () => [], getElementById: () => null }));
});
