import type { ComuneDetail } from './types';
import { sourceLabel } from './source';
import { monthLabel } from './util';

/**
 * Grafico a barre della pioggia mensile con la media storica come tacca.
 * Barre piene = passato (misurato o ricostruito); tratteggiate = previsione/stagionale; vuote = solo media storica.
 */
export function rainChart(d: ComuneDetail, highlight: string): string {
  const w = d.weather;
  const n = w.months.length;
  const W = 340, H = 150, padL = 30, padB = 22, padT = 8;
  const plotW = W - padL - 4, plotH = H - padB - padT;
  const max = Math.max(50, ...w.rain, ...w.normalRain) * 1.1;
  const step = plotW / n;
  const barW = Math.max(3, step - 2); // 2px di spazio tra le barre
  const y = (v: number) => padT + plotH - (v / max) * plotH;

  const ticks = [0, 50, 100, 150, 200, 300, 400].filter(t => t <= max);
  let svg = `<svg viewBox="0 0 ${W} ${H}" class="chart" role="img" aria-label="Pioggia mensile">
    <defs><pattern id="hatch" width="4" height="4" patternUnits="userSpaceOnUse" patternTransform="rotate(45)">
      <rect width="4" height="4" fill="#e7d3b0"/><line x1="0" y1="0" x2="0" y2="4" stroke="#8e5426" stroke-width="1.5"/></pattern></defs>`;
  for (const t of ticks) {
    svg += `<line x1="${padL}" x2="${W - 4}" y1="${y(t)}" y2="${y(t)}" class="grid"/>
      <text x="${padL - 4}" y="${y(t) + 3}" class="axis" text-anchor="end">${t}</text>`;
  }

  w.months.forEach((m, i) => {
    const x = padL + i * step + 1;
    const v = w.rain[i];
    const src = w.src[i];
    const normal = w.normalRain[Number(m.slice(5)) - 1];
    const fill = src === 'oss' ? '#8e5426' : src === 'clim' ? 'none' : 'url(#hatch)';
    const stroke = src === 'clim' ? 'stroke="#8e5426" stroke-dasharray="2 2"' : '';
    const top = y(v);
    const hgt = Math.max(0, padT + plotH - top);
    const r = Math.min(4, barW / 2, hgt);
    const sel = m === highlight ? ' sel' : '';
    const tip = `${monthLabel(m)}: ${Math.round(v)} mm (media ${Math.round(normal)} mm) · ${sourceLabel(src, w.ms?.[i])}`;
    svg += `<g class="bar${sel}" data-tip="${tip}" tabindex="0">
      <rect x="${x - 1}" y="${padT}" width="${step}" height="${plotH}" fill="transparent"/>
      <path d="M${x},${padT + plotH} V${top + r} q0,-${r} ${r},-${r} h${barW - 2 * r} q${r},0 ${r},${r} V${padT + plotH} Z" fill="${fill}" ${stroke}/>
      <line x1="${x - 0.5}" x2="${x + barW + 0.5}" y1="${y(normal)}" y2="${y(normal)}" class="normal"/>
    </g>`;
    if (m.endsWith('-01') || i === 0) {
      svg += `<text x="${x}" y="${H - 6}" class="axis">${m.endsWith('-01') ? m.slice(0, 4) : monthLabel(m)}</text>`;
    }
  });
  svg += `<text x="4" y="${padT + 6}" class="axis">mm</text></svg>`;

  return `<div class="chart-wrap">${svg}<div class="chart-tip" aria-live="polite"></div></div>
    <div class="legend-row">
      <span><i class="sw" style="background:#8e5426"></i>Mesi passati</span>
      <span><i class="sw hatch"></i>Previsione</span>
      <span><i class="sw outline"></i>Media storica</span>
      <span><i class="sw tick"></i>Media del mese</span>
    </div>`;
}

export function bindChartTips(root: HTMLElement) {
  root.querySelectorAll<HTMLElement>('.chart-wrap').forEach(wrap => {
    const tip = wrap.querySelector<HTMLElement>('.chart-tip')!;
    const show = (el: Element) => { tip.textContent = el.getAttribute('data-tip') ?? ''; tip.classList.add('on'); };
    wrap.querySelectorAll('.bar').forEach(b => {
      b.addEventListener('mouseenter', () => show(b));
      b.addEventListener('focus', () => show(b));
      b.addEventListener('click', () => show(b));
    });
    wrap.addEventListener('mouseleave', () => tip.classList.remove('on'));
  });
}
