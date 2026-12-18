for (const form of document.querySelectorAll("[data-project-roster]")) {
    const rows = Array.from(form.querySelectorAll("[data-roster-name]"));
    const search = form.querySelector("[data-roster-search]");
    const clear = form.querySelector("[data-roster-clear]");
    const submit = form.querySelector('[type="submit"]');
    const status = form.querySelector("[data-roster-status]");
    const selected = form.querySelector("[data-roster-selected]");
    const spots = Number(form.dataset.spots);

    function filter() {
        const query = search.value.trim().toLowerCase();
        let matches = 0;
        for (const row of rows) {
            row.hidden = !row.dataset.rosterName.toLowerCase().includes(query);
            if (!row.hidden) matches++;
        }
        form.querySelector("[data-roster-empty]").hidden = matches !== 0;
    }

    function update() {
        const count = form.querySelectorAll("input:checked").length;
        selected.replaceChildren();
        selected.hidden = count === 0;
        for (const row of rows) {
            const box = row.querySelector("input");
            box.disabled = !box.checked && count >= spots;
            row.classList.toggle("opacity-50", box.disabled);
            if (!box.checked) continue;

            const chip = document.createElement("button");
            chip.type = "button";
            chip.className = "btn btn-sm btn-outline-primary rounded-pill text-break";
            chip.textContent = row.dataset.rosterName + " ×";
            chip.setAttribute("aria-label", "Deselect " + row.dataset.rosterName);
            chip.addEventListener("click", () => {
                box.checked = false;
                update();
                search.focus();
            });
            selected.append(chip);
        }
        filter();
        clear.hidden = count === 0;
        status.textContent = `${count} selected · ${spots - count} spot${spots - count === 1 ? "" : "s"} left`;
        submit.disabled = !count || count > spots;
        submit.textContent = count ? `Add ${count} member${count === 1 ? "" : "s"}` : "Add to project";
    }

    search.hidden = false;
    search.addEventListener("input", filter);
    form.addEventListener("change", update);
    clear.addEventListener("click", () => {
        for (const box of form.querySelectorAll("input:checked")) box.checked = false;
        search.value = "";
        update();
        search.focus();
    });
    window.addEventListener("pageshow", update);
    update();
}
