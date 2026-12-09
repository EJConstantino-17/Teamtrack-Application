for (const picker of document.querySelectorAll(".workspace-assignee-picker")) {
    const trigger = picker.querySelector("summary");
    const selection = picker.querySelector("[data-assignee-summary]");

    picker.addEventListener("change", () => {
        const names = Array.from(picker.querySelectorAll("input:checked"), input => input.labels[0].textContent.trim());
        selection.textContent = names.join(", ") || "Select assignees";
    });

    picker.addEventListener("keydown", event => {
        if (event.key === "Escape" && picker.open) {
            picker.open = false;
            trigger.focus();
        }
    });

    document.addEventListener("click", event => {
        if (picker.open && !picker.contains(event.target)) picker.open = false;
    });
}
