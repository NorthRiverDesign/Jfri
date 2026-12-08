// Streams a deployment's log by polling the JSON log endpoint (no inline script: the CSP forbids it),
// and ticks off the checklist as the log reaches each step's "==> " line.
(() => {
	const log = document.getElementById("log");
	if (!log) {
		return;
	}
	const id = log.dataset.deployment;
	const status = document.getElementById("status");
	const result = document.getElementById("result");
	const now = document.getElementById("now");
	const logBox = document.getElementById("log-box");
	const steps = Array.from(document.querySelectorAll("#steps li")).map(li => ({ li, matches: li.dataset.match.split("|") }));
	let current = -1;
	let partial = "";
	let offset = 0;
	let first = true;

	// Steps only move forward: a later line that happens to match an earlier step doesn't undo progress.
	function read(text) {
		const lines = (partial + text).split("\n");
		partial = lines.pop();
		for (const line of lines) {
			const at = line.indexOf("==> ");
			if (at < 0) {
				continue;
			}
			const title = line.slice(at + 4).trim();
			now.textContent = title;
			for (let i = Math.max(current, 0); i < steps.length; i++) {
				if (steps[i].matches.some(m => title.startsWith(m))) {
					current = i;
					break;
				}
			}
		}
	}

	function render(state) {
		steps.forEach((step, i) => {
			const done = state === "succeeded" || i < current;
			const here = i === Math.max(current, 0) && current >= 0;
			step.li.className = done ? "done"
				: state === "failed" && i === Math.max(current, 0) ? "failed"
				: state === "running" && here ? "active"
				: "";
		});
		if (state === "succeeded") {
			now.textContent = "Done.";
		} else if (state === "failed") {
			now.textContent = "";
			logBox.open = true;
		} else if (state === "running" && current < 0) {
			now.textContent = "Starting…";
		}
	}

	async function poll() {
		let data;
		try {
			const response = await fetch(`/api/deployments/${id}/log?offset=${offset}`, { credentials: "same-origin" });
			if (!response.ok) {
				throw new Error(`HTTP ${response.status}`);
			}
			data = await response.json();
		} catch {
			setTimeout(poll, 5000);
			return;
		}
		if (first) {
			log.textContent = "";
			first = false;
		}
		if (data.text) {
			const atBottom = window.innerHeight + window.scrollY >= document.body.offsetHeight - 40;
			log.textContent += data.text;
			read(data.text);
			if (atBottom && logBox.open) {
				window.scrollTo(0, document.body.scrollHeight);
			}
		}
		offset = data.offset;
		status.textContent = data.status;
		status.className = `badge ${data.status}`;
		const finished = data.status === "succeeded" || data.status === "failed";
		if (finished) {
			read("\n");
		}
		render(data.status);
		if (finished) {
			result.textContent = "";
			if (data.url) {
				const a = document.createElement("a");
				a.href = data.url;
				a.textContent = data.url;
				a.className = "live";
				a.target = "_blank";
				a.rel = "noopener noreferrer";
				result.appendChild(a);
			}
			if (data.error) {
				const span = document.createElement("span");
				span.className = "error";
				span.textContent = data.error;
				result.appendChild(span);
			}
			if (log.textContent === "") {
				log.textContent = "(no log output)";
			}
			return;
		}
		setTimeout(poll, 1500);
	}

	poll();
})();
