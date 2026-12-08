// The infrastructure slider on an app's page: shows the chosen level's description and price as it
// moves, without saving. The button saves it. Without this script the slider and button still work.
(() => {
	const slider = document.getElementById("tier");
	if (!slider) {
		return;
	}
	const form = slider.form;
	const panels = Array.from(form.querySelectorAll(".tier-panel"));
	const marks = Array.from(form.querySelectorAll(".tier-marks span"));
	const button = form.querySelector("button[type=submit]");
	const current = slider.dataset.current;

	function show() {
		const value = slider.value;
		let name = "";
		let blocked = false;
		for (const panel of panels) {
			const here = panel.dataset.tier === value;
			panel.hidden = !here;
			if (here) {
				name = panel.dataset.name;
				blocked = panel.dataset.blocked === "true";
			}
		}
		for (const mark of marks) {
			mark.classList.toggle("selected", mark.dataset.tier === value);
		}
		slider.setAttribute("aria-valuetext", name);
		button.textContent = value === current ? `${name} is chosen` : `${button.dataset.label} ${name}`;
		button.disabled = blocked || value === current;
	}

	// The labels under the slider pick their level too.
	for (const mark of marks) {
		mark.addEventListener("click", () => {
			slider.value = mark.dataset.tier;
			show();
		});
	}
	slider.addEventListener("input", show);
	show();
})();
