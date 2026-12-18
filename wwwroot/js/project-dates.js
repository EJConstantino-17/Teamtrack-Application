const projectStart = document.getElementById("StartDate");
const projectEnd = document.getElementById("TargetEndDate");

function updateProjectDates() {
    const parts = new Intl.DateTimeFormat("en-CA", {
        timeZone: "Asia/Manila", year: "numeric", month: "2-digit", day: "2-digit"
    }).formatToParts(new Date());
    const date = Object.fromEntries(parts.map(part => [part.type, part.value]));
    const today = [date.year, date.month, date.day].join("-");
    projectStart.min = today;
    projectEnd.min = projectStart.value > today ? projectStart.value : today;
}

projectStart.addEventListener("input", updateProjectDates);
window.addEventListener("focus", updateProjectDates);
window.addEventListener("pageshow", updateProjectDates);
updateProjectDates();
