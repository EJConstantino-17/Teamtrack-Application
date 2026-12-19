"use strict";
const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const groups = require("../../wwwroot/js/groups.js");
const ids = Array.from({length: 13}, (_, i) => "member-" + i);
for (const [label, selected, expected] of [
    ["leader only", ids.slice(0,1), true],
    ["exactly twelve", ids.slice(0,12), true],
    ["thirteen", ids, false],
    ["leader missing", ids.slice(1,3), false],
    ["outside candidate", [ids[0], "unknown"], false],
    ["duplicate selected id", [ids[0], ids[0]], true]
]) {
    test("roster selection: " + label, () => {
        // Arrange / Act
        const actual = groups.rosterSelection(ids, selected, ids[0]);
        // Assert
        assert.equal(actual.valid, expected);
        assert.equal(actual.count, new Set(selected).size);
    });
}
function fakeField(value, checked) {
    const events = new Map();
    return { value, checked, disabled: false, textContent: "", focused: false,
        addEventListener(name, callback) { events.set(name, callback); },
        trigger(name, event = {}) { events.get(name)?.(event); },
        focus() { this.focused = true; } };
}
test("roster UI blocks excess members and recovers after selection changes", () => {
    const checkboxes = ids.map(id => fakeField(id, true));
    checkboxes[0].disabled = true;
    const count = fakeField(), error = fakeField(), submit = fakeField(), form = fakeField();
    form.dataset = { groupManagerId: ids[0] };
    form.querySelectorAll = () => checkboxes;
    form.querySelector = selector => ({"[data-group-roster-count]": count, "[data-group-roster-error]": error, "[data-group-roster-submit]": submit})[selector];
    groups.initRosterForm(form);
    assert.equal(submit.disabled, true);
    assert.match(error.textContent, /12/);
    let prevented = false;
    form.trigger("submit", { preventDefault() { prevented = true; } });
    assert.equal(prevented, true);
    assert.equal(checkboxes[1].focused, true);
    checkboxes[12].checked = false;
    checkboxes[12].trigger("change");
    assert.equal(submit.disabled, false);
    assert.equal(count.textContent, "12 of 12 members selected.");
    assert.equal(error.textContent, "");
});
const root = path.resolve(__dirname, "../..");
const read = file => fs.readFileSync(path.join(root, file), "utf8");
test("My Tracks uses native disclosures and places invitation entry before the groups", () => {
    const view = read("Views/Projects/Index.cshtml");
    const card = read("Views/Projects/_TrackCard.cshtml");
    assert.match(view, /id="group-invitations-heading"[\s\S]*id="tracks-heading"[\s\S]*id="archived-heading"/);
    assert.match(view, /PartialAsync\("_TrackCard"/);
    assert.match(card, /<details id="track-group-@track.Id"/);
    assert.match(card, /<summary class="track-summary">/);
    assert.match(card, /@if \(track.CanCreateProject\)/);
    assert.match(view, /asp-controller="Groups" asp-action="Create"/);
});
test("former group history has no project or roster links", () => {
    const history = read("Views/Projects/Index.cshtml").split("@foreach (var former in Model.FormerGroups)")[1];
    assert.match(history, /@former.Name/);
    assert.match(history, /Former member/);
    assert.doesNotMatch(history, /<a\b|_TrackCard|asp-controller/);
});
test("group and project removal use a named confirmation with a separate cancel action", () => {
    for (const area of ["Groups", "Projects"]) {
        const view = read("Views/" + area + "/Details.cshtml");
        assert.match(view, /asp-action="RemoveMember"[^]*?PartialAsync\("_MembershipConfirmation", \("Remove from \w+", member.Name,/);
    }
    const dialog = read("Views/Shared/_MembershipConfirmation.cshtml");
    assert.match(dialog, /<dialog[^]*?@Model.Name/);
    assert.match(dialog, /type="button"[^>]*command="close"[^>]*>Cancel/);
    assert.match(dialog, /type="submit" name="confirmed" value="true"/);
});
test("project creation binds a group ID and displays its name read-only", () => {
    const view = read("Views/Projects/Create.cshtml");
    assert.match(view, /type="hidden" asp-for="GroupId"/);
    assert.match(view, /id="selected-group"[^\n]+readonly/);
    assert.match(view, /asp-for="Title"[^\n]+autofocus/);
    assert.doesNotMatch(view, /asp-for="GroupName"/);
});
test("main layout has a single My Tracks navigation link", () => {
    const view = read("Views/Shared/_Layout.cshtml");
    assert.equal((view.match(/>My Tracks<\/a>/g)||[]).length, 1);
    assert.doesNotMatch(view, />My (projects|groups)<\/a>/i);
});
