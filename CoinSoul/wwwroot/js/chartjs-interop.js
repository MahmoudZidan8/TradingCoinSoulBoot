// Minimal Chart.js interop for Blazor (no leaks, stable keys)
window.chartjsInterop = (function () {
    const _charts = {};

    function destroy(key) {
        const chart = _charts[key];
        if (chart) {
            try { chart.destroy(); } catch (e) { }
            delete _charts[key];
        }
    }

    function render(key, canvas, config) {
        if (!key) throw new Error("chart key is required");

        let el = canvas;
        if (typeof canvas === "string") el = document.getElementById(canvas);
        if (!el) throw new Error("canvas not found");

        destroy(key);

        const ctx = el.getContext("2d");
        if (!ctx) throw new Error("cannot get 2d context");

        _charts[key] = new Chart(ctx, config);
    }

    function update(key, labels, datasets) {
        const chart = _charts[key];
        if (!chart) return;

        chart.data.labels = labels;
        chart.data.datasets = datasets;
        chart.update();
    }

    return { render, update, destroy };
})();

window.renderEquityChart = function (canvasId, labels, values) {

    const ctx = document.getElementById(canvasId);

    if (!ctx) return;

    new Chart(ctx, {
        type: 'line',
        data: {
            labels: labels,
            datasets: [{
                label: 'Equity',
                data: values,
                borderColor: '#22c55e',
                backgroundColor: 'rgba(34,197,94,0.1)',
                tension: 0.3
            }]
        },
        options: {
            responsive: true,
            maintainAspectRatio: false
        }
    });
};
