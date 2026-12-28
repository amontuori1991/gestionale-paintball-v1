const {chromium} = require('playwright');
const fs = require('node:fs');
const assert = require('node:assert/strict');
(async () => {
    const source = fs.readFileSync('FullMetalPaintballCarmagnola/Views/Statistiche/Index.cshtml', 'utf8');
    const start = source.indexOf("new Chart(document.getElementById('chartYtd')");
    const end = source.indexOf('// CHART 5:', start);
    const code = source.slice(start, end).replaceAll('@annoPrecedente', '2026');
    const browser = await chromium.launch({channel:'chrome',headless:true});
    try {
        for (const months of [1,2]) {
            const page = await browser.newPage({viewport:{width:390,height:844}});
            await page.setContent('<div style="width:350px;height:340px"><canvas id="chartYtd"></canvas></div>');
            await page.addScriptTag({url:'https://cdn.jsdelivr.net/npm/chart.js@4.4.8/dist/chart.umd.min.js'});
            await page.addScriptTag({content:`
                const currentYear=2027, ytdLabels=${JSON.stringify(months===1?['gennaio']:['gennaio','febbraio'])};
                const singleYtdMonth=ytdLabels.length===1;
                const ytdCorrente=[3,4].slice(0,${months}), ytdPrecedente=[5,7].slice(0,${months});
                const ytdCancCurr=Array(${months}).fill(0), ytdCancPrev=Array(${months}).fill(0);
                const COLOR_CONF_CURR='#245a43',COLOR_CONF_PREV='#a9c2b3',COLOR_BORDER_CURR='#245a43',COLOR_BORDER_PREV='#739687',COLOR_BORDER_CANC='#bd5757',COLOR_BORDER_CANC_L='#dda0a0';
                const barLabelPlugin={id:'testLabels'};
                Chart.defaults.animation=false;
                ${code}
            `});
            const actual = await page.evaluate(() => {
                const chart=Chart.getChart('chartYtd');
                return {type:chart.config.type, current:chart.data.datasets[0].data[0],previous:chart.data.datasets[1].data[0],
                    points:chart.getDatasetMeta(0).data.map(p => ({x:p.x,y:p.y})),width:chart.width};
            });
            assert.equal(actual.type,months===1?'bar':'line');
            assert.equal(actual.current,3); assert.equal(actual.previous,5);
            assert(actual.points.every(p=>Number.isFinite(p.x)&&Number.isFinite(p.y)));
            if(months===1) assert(actual.points[0].x>40 && actual.points[0].x<actual.width-20);
            await page.close();
        }
        console.log('PASS: January bars visible on mobile, February lines, 2027/2026 values unchanged');
    } finally { await browser.close(); }
})();
