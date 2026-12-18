// Delegate events so the grid can be mounted and removed by Blazor without retaining rows.
(() => {
    function begin(grip) {
        const header = grip.closest("th");
        const table = header.closest("table");
        const index = header.cellIndex;
        const widths = Array.from(header.parentElement.cells, cell => cell.offsetWidth);
        const available = table.parentElement.clientWidth;
        const initialOverflow = Math.max(0, table.offsetWidth - available);
        const min = [widths[0], 150, 78, 92];
        const direction = getComputedStyle(table).direction === "rtl" ? -1 : 1;

        function resize(delta) {
            const next = widths.slice();
            next[index] = Math.max(min[index], widths[index] + Math.round(delta));
            // Trade space with the columns to the right in reading order. Beyond
            // their minimum widths, expand the scrollable table instead.
            let remaining = next[index] - widths[index];
            // When narrowing an oversized column, remove horizontal overflow first.
            if (remaining < 0) remaining = Math.min(0, remaining + initialOverflow);
            for (let i = index + 1; i < next.length && remaining; i++) {
                const take = Math.min(remaining, widths[i] - min[i]);
                next[i] -= take;
                remaining -= take;
            }
            const overflow = next.reduce((a, b) => a + b) > available;
            table.style.setProperty("--url-min", (overflow ? next[1] : min[1]) + "px");
            table.style.setProperty("--format-width", next[2] + "px");
            table.style.setProperty("--size-width", next[3] + "px");
        }

        function fit() {
            const ctx = document.createElement("canvas").getContext("2d");
            const cell = table.tBodies[0].rows[0]?.cells[index];
            if (!cell) return;
            const style = getComputedStyle(cell);
            ctx.font = style.font;
            let longest = 0;
            for (const row of table.tBodies[0].rows)
                longest = Math.max(longest, ctx.measureText(row.cells[index].textContent).width);
            const padding = parseFloat(style.paddingLeft) + parseFloat(style.paddingRight);
            resize(Math.ceil(longest + padding + 4) - widths[index]);
        }
        return { direction, resize, fit };
    }

    document.addEventListener("pointerdown", event => {
        const grip = event.target.closest(".column-grip");
        if (!grip || event.button !== 0 || !event.isPrimary) return;
        const { direction, resize } = begin(grip);
        grip.setPointerCapture(event.pointerId);
        grip.classList.add("dragging");
        const move = e => resize(direction * (e.clientX - event.clientX));
        grip.addEventListener("pointermove", move);
        grip.addEventListener("lostpointercapture", () => {
            grip.removeEventListener("pointermove", move);
            grip.classList.remove("dragging");
        }, { once: true });
    });

    document.addEventListener("dblclick", event => {
        const grip = event.target.closest(".column-grip");
        if (grip) begin(grip).fit();
    });
    document.addEventListener("keydown", event => {
        if (!event.target.matches(".column-grip")) return;
        if (!["ArrowLeft", "ArrowRight", "Enter"].includes(event.key)) return;
        event.preventDefault();
        const { direction, resize, fit } = begin(event.target);
        if (event.key === "Enter") fit();
        else resize((event.key === "ArrowRight" ? 16 : -16) * direction);
    });
})();
