const test = require("node:test");
const assert = require("node:assert/strict");
const { uploadError, initializeDeliverableUploads } = require("../../wwwroot/js/deliverable-upload.js");
const { initializeTaskFilters } = require("../../wwwroot/js/task-filters.js");
const maximumBytes = 10 * 1024 * 1024;

function fakeUpload(id, size) {
    const listeners = {};
    const formListeners = {};
    const error = { textContent: "" };
    const input = {
        dataset: { maxUploadBytes: String(maximumBytes), uploadErrorId: id },
        files: size == null ? [] : [{ size }],
        attributes: {},
        validityMessage: "",
        focused: false,
        form: { addEventListener: (event, action) => { formListeners[event] = action; } },
        addEventListener: (event, action) => { listeners[event] = action; },
        setCustomValidity: function (message) { this.validityMessage = message; },
        setAttribute: function (key, value) { this.attributes[key] = value; },
        focus: function () { this.focused = true; }
    };
    return { input, error, change: () => listeners.change(), submit: event => formListeners.submit(event), reset: () => formListeners.reset() };
}
function uploadDocument(items) {
    return {
        querySelectorAll: () => items.map(item => item.input),
        getElementById: id => items.find(item => item.input.dataset.uploadErrorId === id)?.error ?? null
    };
}
function submitEvent() {
    return { prevented: false, preventDefault() { this.prevented = true; } };
}

test("a link-only submission has no file-size error", () => {
    assert.equal(uploadError(undefined, maximumBytes), "");
});
test("an empty selected file is rejected", () => {
    assert.match(uploadError({ size: 0 }, maximumBytes), /not empty/);
});
test("exactly 10 MB is accepted", () => {
    assert.equal(uploadError({ size: maximumBytes }, maximumBytes), "");
});
test("one byte above 10 MB is rejected", () => {
    assert.match(uploadError({ size: maximumBytes + 1 }, maximumBytes), /10 MB/);
});
test("two expanded tasks validate their own inputs and error messages independently", () => {
    const first = fakeUpload("task-1-error", 15);
    const second = fakeUpload("task-2-error", maximumBytes + 1);
    initializeDeliverableUploads(uploadDocument([first, second]));
    second.change();
    assert.equal(first.error.textContent, "");
    assert.equal(first.input.validityMessage, "");
    assert.match(second.error.textContent, /10 MB/);
    assert.equal(second.input.attributes["aria-invalid"], "true");
});
test("an invalid submission is prevented and focuses that task's file input", () => {
    const item = fakeUpload("task-2-error", maximumBytes + 1);
    initializeDeliverableUploads(uploadDocument([item]));
    const event = submitEvent();
    item.submit(event);
    assert.equal(event.prevented, true);
    assert.equal(item.input.focused, true);
});
test("replacing an oversized file clears custom validity and permits submission", () => {
    const item = fakeUpload("task-2-error", maximumBytes + 1);
    initializeDeliverableUploads(uploadDocument([item]));
    item.change();
    item.input.files = [{ size: 100 }];
    item.change();
    const event = submitEvent();
    item.submit(event);
    assert.equal(item.error.textContent, "");
    assert.equal(item.input.validityMessage, "");
    assert.equal(item.input.attributes["aria-invalid"], "false");
    assert.equal(event.prevented, false);
});
test("clearing a file to use a link removes the old size error", () => {
    const item = fakeUpload("task-2-error", maximumBytes + 1);
    initializeDeliverableUploads(uploadDocument([item]));
    item.change();
    item.input.files = [];
    item.change();
    assert.equal(item.error.textContent, "");
    assert.equal(item.input.validityMessage, "");
});
test("form reset clears a previous custom validity error", () => {
    const item = fakeUpload("task-2-error", maximumBytes + 1);
    initializeDeliverableUploads(uploadDocument([item]));
    item.change();
    item.reset();
    assert.equal(item.error.textContent, "");
    assert.equal(item.input.validityMessage, "");
});
test("a read-only Tasks page with no upload inputs initializes safely", () => {
    assert.doesNotThrow(() => initializeDeliverableUploads(uploadDocument([])));
});
test("an input outside a form is ignored safely", () => {
    const item = fakeUpload("orphan", 10);
    item.input.form = null;
    assert.doesNotThrow(() => initializeDeliverableUploads(uploadDocument([item])));
});

function fakeFilters(statuses) {
    const values = ["all", "NotStarted", "InProgress", "ForReview", "Done"];
    const buttons = values.map(value => ({
        dataset: { taskFilter: value }, attributes: {},
        setAttribute(key, value) { this.attributes[key] = value; },
        closest() { return this; }
    }));
    const tasks = statuses.map(status => ({ dataset: { taskStatus: status }, hidden: false, open: true }));
    const empty = { hidden: true };
    let onClick;
    const filters = {
        hidden: true,
        querySelectorAll: () => buttons,
        addEventListener: (_, action) => { onClick = action; },
        contains: item => buttons.includes(item)
    };
    const doc = {
        querySelector: selector => selector === "[data-task-filters]" ? filters : empty,
        querySelectorAll: () => tasks
    };
    initializeTaskFilters(doc);
    return { tasks, buttons, filters, empty, choose: value => onClick({ target: buttons.find(button => button.dataset.taskFilter === value) }) };
}
test("filtering keeps task bodies together and preserves the open state", () => {
    const fixture = fakeFilters(["InProgress", "Done"]);
    fixture.choose("Done");
    assert.equal(fixture.tasks[0].hidden, true);
    assert.equal(fixture.tasks[1].hidden, false);
    assert.equal(fixture.tasks[0].open, true);
    assert.equal(fixture.buttons.find(button => button.dataset.taskFilter === "Done").attributes["aria-pressed"], "true");
});
test("no matches shows a message; All restores every task", () => {
    const fixture = fakeFilters(["InProgress", "Done"]);
    fixture.choose("ForReview");
    assert.equal(fixture.empty.hidden, false);
    fixture.choose("all");
    assert.equal(fixture.empty.hidden, true);
    assert.ok(fixture.tasks.every(task => !task.hidden));
});
test("filter initialization handles an empty task list without a toolbar", () => {
    assert.doesNotThrow(() => initializeTaskFilters({ querySelector: () => null }));
});
