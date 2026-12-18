const closeEvaluationDialog = document.getElementById("close-evaluation");
if (closeEvaluationDialog) {
    document.querySelector("[data-close-evaluation]").addEventListener("click", () => closeEvaluationDialog.showModal());
}

const evaluation = document.querySelector("[data-evaluation-form]");

if (evaluation) {
    const panels = Array.from(evaluation.querySelectorAll("[data-evaluation-panel]"));
    const targets = Array.from(evaluation.querySelectorAll("[data-evaluation-target]"));
    const navigation = evaluation.querySelector("[data-evaluation-navigation]");
    const next = evaluation.querySelector("[data-evaluation-next]");
    let current = 0;

    function show(index, focus = false) {
        current = index;
        for (let position = 0; position < panels.length; position++) {
            const active = position === index;
            panels[position].hidden = !active;
            targets[position].setAttribute("aria-pressed", String(active));
            const complete = panels[position].querySelectorAll("input[type=radio]:checked").length
                === panels[position].querySelectorAll(".evaluation-criterion").length;
            targets[position].querySelector("small").textContent = active ? "Rating now" : complete ? "Ready" : "Not yet";
        }
        next.hidden = index >= panels.length - 1;
        if (focus) panels[index].querySelector("input[type=radio]").focus();
    }

    targets.forEach((target, index) => target.addEventListener("click", () => show(index)));
    next.addEventListener("click", () => show(current + 1, true));
    evaluation.addEventListener("change", () => show(current));
    let invalidPanelShown = false;
    evaluation.addEventListener("invalid", event => {
        if (invalidPanelShown) return;
        const index = panels.indexOf(event.target.closest("[data-evaluation-panel]"));
        if (index >= 0) {
            show(index);
            invalidPanelShown = true;
            setTimeout(() => { invalidPanelShown = false; }, 0);
        }
    }, true);

    navigation.hidden = false;
    show(0);
}
