for (const deadline of document.querySelectorAll('.workspace-task-create input[type="datetime-local"][min]')) {
    const offset = Number(deadline.dataset.offsetMinutes);
    const error = deadline.form.querySelector('[data-valmsg-for="Deadline"]');
    let typing = false;

    function refreshMinimum() {
        // The picker uses Philippine wall time regardless of the device's time zone.
        const nextMinute = new Date(Date.now() + (offset + 1) * 60000);
        deadline.min = nextMinute.toISOString().slice(0, 16);
    }

    function checkSelection() {
        refreshMinimum();
        if (deadline.validity.rangeUnderflow) {
            deadline.value = "";
            error.textContent = deadline.dataset.msgMin;
        } else if (deadline.value && error.textContent === deadline.dataset.msgMin) {
            error.textContent = "";
        }
    }

    // Let keyboard users finish typing all the date segments before checking them.
    deadline.addEventListener("keydown", event => {
        typing = /^\d$/.test(event.key);
    });
    deadline.addEventListener("pointerdown", () => {
        typing = false;
        refreshMinimum();
    });
    deadline.addEventListener("input", () => {
        if (!typing) checkSelection();
    });
    deadline.addEventListener("blur", () => {
        typing = false;
        checkSelection();
    });
    deadline.form.addEventListener("submit", event => {
        refreshMinimum();
        if (!deadline.reportValidity()) event.preventDefault();
    }, true);
    window.addEventListener("pageshow", checkSelection);
    function tick() {
        if (typing) refreshMinimum();
        else checkSelection();
        setTimeout(tick, 60000 - Date.now() % 60000);
    }
    tick();
}
