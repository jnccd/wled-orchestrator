namespace AmbilightCaptureServer;

/// <summary>
/// The settings page: a visual zone editor served by the same Kestrel host.
///
/// The background is a real screenshot (one GDI blit on demand), so orientation and placement can be judged by eye
/// instead of inferred from colour swatches. Drag on the image to draw a strip segment, type the LED range it
/// represents, and the server gets one zone per LED along that segment. LEDs not covered by any zone are sent as
/// black, which is what makes gaps and corners work.
/// </summary>
public static class WebUi
{
    public const string Html = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<title>Ambilight capture</title>
<style>
  :root { color-scheme: dark; }
  body { margin: 0; font: 13px/1.45 system-ui, sans-serif; background: #14161a; color: #dfe3e8; display: flex; height: 100vh; }
  aside { width: 400px; padding: 14px; border-right: 1px solid #2a2f36; box-sizing: border-box; overflow: auto; }
  main { flex: 1; padding: 14px; box-sizing: border-box; display: flex; flex-direction: column; }
  h1 { font-size: 15px; margin: 0 0 10px; font-weight: 600; }
  h2 { font-size: 12px; margin: 16px 0 6px; color: #9aa4b2; font-weight: 600; text-transform: uppercase; letter-spacing: .04em; }
  label { display: block; margin: 8px 0 2px; color: #9aa4b2; font-size: 12px; }
  input, select, textarea, button { font: inherit; background: #1d2127; color: #e6e9ee;
    border: 1px solid #333a44; border-radius: 4px; padding: 4px 6px; width: 100%; box-sizing: border-box; }
  textarea { height: 150px; font-family: ui-monospace, monospace; font-size: 11px; }
  button { cursor: pointer; background: #232830; border-color: #333a44; color: #dfe3e8; margin-top: 8px; }
  button.primary { background: #2a6df4; border-color: #2a6df4; color: #fff; }
  button:disabled { opacity: .45; cursor: default; }
  .row { display: flex; gap: 8px; } .row > * { flex: 1; }
  .muted { color: #8b95a3; font-size: 11px; margin-top: 4px; }
  .stat { font-family: ui-monospace, monospace; font-size: 11px; color: #9aa4b2; margin-top: 10px; white-space: pre-wrap; }
  .stage { position: relative; flex: 1; min-height: 0; background: #0b0d10; border: 1px solid #2a2f36; border-radius: 4px; overflow: hidden; }
  .stage img { position: absolute; inset: 0; width: 100%; height: 100%; object-fit: contain; opacity: .85; }
  .stage svg { position: absolute; cursor: crosshair; }
  .pending { fill: rgba(90,160,255,.18); stroke: #5aa0ff; stroke-width: .0035; stroke-dasharray: .01 .008; }
  .pending.erase { fill: rgba(255,80,80,.20); stroke: #ff5a5a; }
</style>
</head>
<body>
<aside>
  <h1>Ambilight capture</h1>

  <h2>Draw a segment</h2>
  <div class="muted">Drag a rectangle over the screenshot, then set the LED range it covers. The low LED index lands where you <em>started</em> the drag. <strong>Middle-drag deletes</strong> every zone it touches.</div>
  <div class="row">
    <div><label>From LED</label><input id="fromLed" type="number" min="0" placeholder="e.g. 0"></div>
    <div><label>To LED</label><input id="toLed" type="number" min="0" placeholder="e.g. 29"></div>
  </div>
  <div class="row">
    <button id="addZones" class="primary" disabled>Add zones</button>
    <button id="dropSelection" disabled>Delete selected</button>
  </div>
  <button id="clear">Clear all zones</button>

  <h2>Whole-strip ring</h2>
  <div class="row">
    <div><label>LEDs</label><input id="total" type="number" value="84" min="4" max="600"></div>
    <div><label>Band depth</label><input id="band" type="number" value="0.06" step="0.01" min="0.01" max="0.4"></div>
  </div>
  <div class="row">
    <div><label>Start corner</label>
      <select id="corner"><option value="tl">top-left</option><option value="tr">top-right</option>
      <option value="br">bottom-right</option><option value="bl">bottom-left</option></select></div>
    <div><label>Direction</label>
      <select id="dir"><option value="cw">clockwise</option><option value="ccw">counter-clockwise</option></select></div>
  </div>
  <button id="gen">Generate ring</button>

  <h2>Output</h2>
  <div class="row">
    <div><label>WLED host</label><input id="sinkHost" type="text" placeholder="192.168.1.20"></div>
    <div><label>Port</label><input id="sinkPort" type="number" value="21324"></div>
  </div>
  <div class="row">
    <div><label>First LED</label><input id="sinkStart" type="number" value="0"></div>
    <div><label>LED count</label><input id="sinkLeds" type="number" value="84"></div>
  </div>
  <button id="applySink" class="primary">Apply output</button>

  <h2>Colour</h2>
  <div class="row">
    <div><label>Hue shift °</label><input id="cHue" type="number" value="0" step="1" min="-180" max="180"></div>
    <div><label>Saturation ×</label><input id="cSat" type="number" value="1" step="0.05" min="0" max="4"></div>
  </div>
  <div class="row">
    <div><label>Brightness ×</label><input id="cBri" type="number" value="1" step="0.05" min="0" max="4"></div>
    <div></div>
  </div>
  <div class="row">
    <div><label>HDR white (nits)</label><input id="cWhite" type="number" value="160" step="5" min="80" max="2000"></div>
    <div></div>
  </div>
  <button id="applyColor" class="primary">Apply colour</button>
  <div class="muted">HDR white is the exposure knob for an HDR desktop: scRGB encodes 1.0 as 80 nits, so this is
  how bright SDR white is on your panel. Raise it if the picture is overexposed.</div>

  <h2>Black bars</h2>
  <div class="row">
    <div><label><input id="bbOn" type="checkbox" style="width:auto;margin-right:6px">Ignore bars</label></div>
    <div><label>Threshold %</label><input id="bbThresh" type="number" value="2" step="0.5" min="0.5" max="20"></div>
  </div>
  <button id="applyBars">Apply bars</button>
  <div class="muted">Letterbox/pillarbox handling, off by default. Zones are remapped into the content area and
  zones inside a bar stay black. Detection runs at most once per second on a small grid.</div>

  <h2>Zone table</h2>
  <textarea id="json" spellcheck="false"></textarea>
  <button id="apply" class="primary">Apply JSON to server</button>
  <div class="stat" id="stat">waitingâ€¦</div>
</aside>

<main>
  <div class="stage" id="stage">
    <img id="bg" alt="screen">
    <svg id="view" viewBox="0 0 1 1" preserveAspectRatio="none"></svg>
  </div>
  <div class="muted">Dashed outlines show the zones the sampler actually uses (they shrink into the picture when black bars are detected). Background is a live screenshot of the primary screen. Zones are drawn as rectangles; the
  fill is the colour each one currently samples, and the number is its LED index.</div>
</main>

<script>
const $ = id => document.getElementById(id);
const svgNS = 'http://www.w3.org/2000/svg';
let zones = [];          // { id, x, y, width, height, inset, led }
let colors = [];
let selected = -1;
let effective = [];   // zones after black-bar remapping, drawn as outlines
let pending = null;      // { x, y, width, height }
let dragging = null;

const clamp01 = v => Math.min(1, Math.max(0, v));

// The screenshot is letterboxed (object-fit: contain), so the zone overlay must be placed on exactly the
// displayed image box. Stretching the overlay to the container was why zones and picture disagreed.
function fitOverlay() {
  const stage = $('stage'), img = $('bg'), svg = $('view');
  const sw = stage.clientWidth || 1, sh = stage.clientHeight || 1;
  const iw = img.naturalWidth || sw, ih = img.naturalHeight || sh;
  const scale = Math.min(sw / iw, sh / ih);
  const w = Math.max(1, Math.round(iw * scale)), h = Math.max(1, Math.round(ih * scale));
  svg.style.left = Math.round((sw - w) / 2) + 'px';
  svg.style.top = Math.round((sh - h) / 2) + 'px';
  svg.style.width = w + 'px';
  svg.style.height = h + 'px';
}

function render() {
  const svg = $('view');
  svg.innerHTML = '';

  zones.forEach((z, i) => {
    const c = colors[i] || { r: 30, g: 30, b: 34 };
    const r = document.createElementNS(svgNS, 'rect');
    r.setAttribute('x', z.x); r.setAttribute('y', z.y);
    r.setAttribute('width', Math.max(0.002, z.width)); r.setAttribute('height', Math.max(0.002, z.height));
    r.setAttribute('fill', `rgb(${c.r},${c.g},${c.b})`);
    r.setAttribute('stroke', i === selected ? '#ffd23f' : '#000');
    r.setAttribute('stroke-width', i === selected ? '0.004' : '0.0015');
    r.style.cursor = 'pointer';
    r.onclick = ev => { ev.stopPropagation(); selected = i; render(); $('dropSelection').disabled = false; };
    svg.appendChild(r);

    if (zones.length <= 150) {
      const t = document.createElementNS(svgNS, 'text');
      t.setAttribute('x', z.x + z.width / 2); t.setAttribute('y', z.y + z.height / 2 + 0.008);
      t.setAttribute('font-size', '0.009'); t.setAttribute('text-anchor', 'middle');
      t.setAttribute('fill', (c.r + c.g + c.b) > 380 ? '#000' : '#eee');
      t.textContent = z.led ?? i;
      svg.appendChild(t);
    }
  });

  // Outlines of what the sampler actually uses - they differ from the editable rectangles when black bars
  // are detected, which is the only way to see the remap from here.
  if (effective.length) {
    effective.forEach(z => {
      const r = document.createElementNS(svgNS, 'rect');
      r.setAttribute('x', z.x); r.setAttribute('y', z.y);
      r.setAttribute('width', Math.max(0.002, z.width)); r.setAttribute('height', Math.max(0.002, z.height));
      r.setAttribute('fill', 'none');
      r.setAttribute('stroke', '#48e0c0');
      r.setAttribute('stroke-width', '0.0015');
      r.setAttribute('stroke-dasharray', '0.006 0.004');
      svg.appendChild(r);
    });
  }

  if (pending) {
    const r = document.createElementNS(svgNS, 'rect');
    r.setAttribute('class', 'pending' + (pending.kind === 'erase' ? ' erase' : ''));
    r.setAttribute('x', pending.x); r.setAttribute('y', pending.y);
    r.setAttribute('width', pending.width); r.setAttribute('height', pending.height);
    svg.appendChild(r);
  }

  $('json').value = JSON.stringify({ source: 'editor', zones }, null, 1);
}

function toNorm(ev) {
  const box = $('view').getBoundingClientRect();
  return { x: clamp01((ev.clientX - box.left) / box.width), y: clamp01((ev.clientY - box.top) / box.height) };
}

$('view').onpointerdown = ev => {
  const erase = ev.button === 1;              // middle button deletes everything the rectangle touches
  if (ev.button !== 0 && !erase) return;
  if (erase) ev.preventDefault();
  const p = toNorm(ev);
  dragging = p;
  pending = { kind: erase ? 'erase' : 'add', start: p, end: p, x: p.x, y: p.y, width: 0, height: 0 };
  $('view').setPointerCapture(ev.pointerId);
};

$('view').onauxclick = ev => { if (ev.button === 1) ev.preventDefault(); };

$('view').onpointermove = ev => {
  if (!dragging) return;
  const p = toNorm(ev);
  pending = {
    kind: pending.kind, start: dragging, end: p,
    x: Math.min(dragging.x, p.x), y: Math.min(dragging.y, p.y),
    width: Math.abs(p.x - dragging.x), height: Math.abs(p.y - dragging.y),
  };
  render();
};

const intersects = (z, r) => z.x < r.x + r.width && z.x + z.width > r.x
                          && z.y < r.y + r.height && z.y + z.height > r.y;

$('view').onpointerup = ev => {
  if (!dragging) return;
  dragging = null;
  if (!pending || pending.width < 0.004 || pending.height < 0.004) { pending = null; render(); return; }

  if (pending.kind === 'erase') {
    const rect = pending, before = zones.length;
    zones = zones.filter(z => !intersects(z, rect));
    pending = null;
    selected = -1;
    $('dropSelection').disabled = true;
    render();
    if (zones.length !== before) apply();
    return;
  }

  // Suggest a LED range that matches the number of "typical" zones the segment could hold.
  const count = Math.max(1, Math.round((pending.width >= pending.height ? pending.width : pending.height) / 0.033));
  const next = zones.length ? Math.max(...zones.map(z => z.led ?? 0)) + 1 : 0;
  $('fromLed').value = next;
  $('toLed').value = next + count - 1;
  $('addZones').disabled = false;
  render();
};

$('addZones').onclick = () => {
  if (!pending) return;
  const from = parseInt($('fromLed').value, 10);
  const to = parseInt($('toLed').value, 10);
  if (isNaN(from) || isNaN(to) || to < from) { $('stat').textContent = 'invalid LED range'; return; }

  const n = to - from + 1;
  const horizontal = pending.width >= pending.height;

  // The low LED index goes where the drag *started*: drawing bottom-up or right-to-left reverses the run,
  // which is what a strip wired up one edge needs.
  const reversed = horizontal
    ? (pending.start.x > pending.end.x)
    : (pending.start.y > pending.end.y);

  for (let i = 0; i < n; i++) {
    const slice = reversed ? (n - 1 - i) : i;   // which slice along the axis this LED occupies
    const f = slice / n;
    zones.push({
      id: 'led-' + (from + i),
      led: from + i,
      x: horizontal ? pending.x + f * pending.width : pending.x,
      y: horizontal ? pending.y : pending.y + f * pending.height,
      width: horizontal ? pending.width / n : pending.width,
      height: horizontal ? pending.height : pending.height / n,
      inset: 0,
    });
  }

  zones.sort((a, b) => (a.led ?? 0) - (b.led ?? 0));
  pending = null;
  $('addZones').disabled = true;
  render();
  apply();
};

$('clear').onclick = () => { zones = []; selected = -1; pending = null; $('dropSelection').disabled = true; render(); apply(); };

$('dropSelection').onclick = () => {
  if (selected < 0) return;
  zones.splice(selected, 1);
  selected = -1;
  $('dropSelection').disabled = true;
  render();
  apply();
};

$('gen').onclick = () => {
  zones = ring(+$('total').value, +$('band').value, $('corner').value, $('dir').value);
  selected = -1; pending = null;
  render();
  apply();
};

$('apply').onclick = () => {
  try {
    const parsed = JSON.parse($('json').value);
    zones = (parsed.zones || []).map((z, i) => ({
      id: z.id || ('led-' + i),
      led: (z.led === undefined || z.led === null) ? null : +z.led,
      x: +z.x, y: +z.y, width: +z.width, height: +z.height, inset: +(z.inset || 0),
    }));
    render();
    apply();
  } catch (e) { $('stat').textContent = 'invalid JSON: ' + e.message; }
};

async function apply() {
  try {
    const res = await fetch('/api/zones', {
      method: 'PUT', headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ source: 'editor', zones }),
    });
    $('stat').textContent = res.ok ? `applied ${zones.length} zones` : `apply failed: ${res.status}`;
  } catch (e) { $('stat').textContent = 'server unreachable'; }
}

// Mirrors ZoneLayouts.Ring: strip order honouring start corner and direction.
function ring(total, band, corner, dir) {
  total = Math.max(4, total | 0);
  const top = Math.max(1, Math.round(total * 0.357));
  const side = Math.max(1, Math.floor((total - 2 * top) / 2));
  const t = Math.max(1, Math.floor((total - 2 * side) / 2));
  const b = total - t - 2 * side;

  const edges = [];
  for (let i = 0; i < t; i++) edges.push({ e: 'top', x: i / t, y: 0, w: 1 / t, h: band });
  for (let i = 0; i < side; i++) edges.push({ e: 'right', x: 1 - band, y: i / side, w: band, h: 1 / side });
  for (let i = 0; i < b; i++) edges.push({ e: 'bottom', x: 1 - (i + 1) / b, y: 1 - band, w: 1 / b, h: band });
  for (let i = 0; i < side; i++) edges.push({ e: 'left', x: 0, y: 1 - (i + 1) / side, w: band, h: 1 / side });

  const order = { tl: ['top','right','bottom','left'], tr: ['right','bottom','left','top'],
                  br: ['bottom','left','top','right'], bl: ['left','top','right','bottom'] }[corner];
  let seq = [];
  for (const name of order) seq = seq.concat(edges.filter(z => z.e === name));
  if (dir === 'ccw') seq.reverse();

  return seq.map((z, i) => ({ id: 'led-' + i, led: i,
    x: +z.x.toFixed(5), y: +z.y.toFixed(5), width: +z.w.toFixed(5), height: +z.h.toFixed(5), inset: 0 }));
}

async function loadSettings() {
  try {
    const s = await fetch('/api/sink').then(r => r.json());
    $('sinkHost').value = s.host || '';
    $('sinkPort').value = s.port ?? 21324;
    $('sinkStart').value = s.start ?? 0;
    $('sinkLeds').value = s.leds ?? 84;
  } catch { }
  try {
    const c = await fetch('/api/color').then(r => r.json());
    $('cHue').value = c.hueShift ?? 0;
    $('cSat').value = c.saturation ?? 1;
    $('cBri').value = c.brightness ?? 1;
    $('cWhite').value = c.hdrWhiteNits ?? 160;
  } catch { }
}

$('applySink').onclick = async () => {
  const host = $('sinkHost').value.trim();
  const body = {
    type: host ? 'wled' : 'none', host: host || null,
    port: +$('sinkPort').value, start: +$('sinkStart').value, leds: +$('sinkLeds').value,
  };
  try {
    const r = await fetch('/api/sink', { method: 'PUT', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) });
    $('stat').textContent = r.ok ? `output -> ${host || 'none'}:${body.port} LEDs ${body.start}..${body.start + body.leds - 1}`
                                : `output failed: ${r.status}`;
  } catch { }
};

async function loadBars() {
  try {
    const b = await fetch('/api/blackbars').then(r => r.json());
    $('bbOn').checked = !!b.enabled;
    $('bbThresh').value = b.thresholdPercent ?? 2;
  } catch { }
}

$('applyBars').onclick = async () => {
  const body = { enabled: $('bbOn').checked, thresholdPercent: +$('bbThresh').value, maxInset: 0.35 };
  try {
    const r = await fetch('/api/blackbars', { method: 'PUT', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) });
    $('stat').textContent = r.ok ? `black bars ${body.enabled ? 'on' : 'off'}` : `bars failed: ${r.status}`;
  } catch { }
};

$('applyColor').onclick = async () => {
  const body = { hueShift: +$('cHue').value, saturation: +$('cSat').value, brightness: +$('cBri').value };
  try {
    const r = await fetch('/api/color', { method: 'PUT', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) });
    $('stat').textContent = r.ok ? 'colour applied' : `colour failed: ${r.status}`;
  } catch { }
};

let bgTick = 0, bgUrl = null, bgBusy = false;

// Fetch into a blob and only swap when it decodes, so a failed capture keeps the last good frame instead of
// blanking the background (which is what a plain src assignment does on error).
async function refreshBg() {
  if (bgBusy) return;
  bgBusy = true;
  try {
    const res = await fetch('/api/preview.bmp?t=' + Date.now(), { cache: 'no-store' });
    if (res.ok) {
      const url = URL.createObjectURL(await res.blob());
      const probe = new Image();
      probe.onload = () => {
        const old = bgUrl;
        bgUrl = url;
        $('bg').src = url;
        fitOverlay(); render();
        if (old) setTimeout(() => URL.revokeObjectURL(old), 2000);
      };
      probe.onerror = () => URL.revokeObjectURL(url);
      probe.src = url;
    }
  } catch { }
  finally { bgBusy = false; }
}
async function tick() {
  try {
    const [c, e] = await Promise.all([
      fetch('/api/colors').then(r => r.json()),
      fetch('/api/effective-zones').then(r => r.json()).catch(() => ({ zones: [] })),
    ]);
    colors = c.colors || [];
    effective = (e.zones || []).length === zones.length ? [] : (e.zones || []);
    render();
  } catch { }
  try {
    const h = await fetch('/api/health').then(r => r.json());
    $('stat').textContent =
      `${h.backend} ${h.format} ${h.width}x${h.height} ${h.readback}\n` +
      `${h.measuredFps.toFixed(1)} fps  ${h.lastFrameMs.toFixed(1)} ms/frame  ${h.encoding}  zones ${h.zones}` +
      (h.note ? `\n${h.note}` : '');
  } catch { }
  if (++bgTick % 3 === 0) refreshBg();
}

(async () => {
  try {
    const z = await fetch('/api/zones').then(r => r.json());
    zones = z.zones || [];
  } catch { }
  if (!zones.length) zones = ring(84, 0.06, 'tl', 'cw');
  loadSettings();
  loadBars();
  refreshBg();
  window.addEventListener('resize', fitOverlay);
  fitOverlay();
  render();
  setInterval(tick, 400);
})();
</script>
</body>
</html>
""";
}
