// Training station STEP -> web/models/station.glb.
//   python step_solids.py <step> station_solids.json      (solid names per module; the STEP gives every solid the SAME default colour)
//   node convert_station.js <step> <out.glb> [deflection_mm]
// Colours are therefore assigned here by module + solid name, following Dobot-MG400/Training-Station/Station.png.
// Every solid is kept (no size filter), except the 9 CAD workpieces (the page draws the store gems instead). Left out: the MG400 arm (parts 172-186), the vacuum tool, gripper and flange, because the page
// animates its own arm; the white base box (mesh 171) stays as the plinth. Same-colour solids of a module are merged into one mesh;
// the belt, the three lamp lenses, the glass and each workpiece stay separate so the page can animate / style them.
// Station frame (Y up) -> robot base frame -> glTF Y-up metres:  gl = ((z_s - z0), (y_s - y0), -(x_s - x0)) / 1000, (x0, y0, z0) = MG400 base axis.
const fs = require('fs');
const occt = require('occt-import-js')();

const MAT = {
  deck:    { c: [0.36, 0.38, 0.40], m: 0.5, r: 0.5 },     // slotted aluminium deck, dark
  alu:     { c: [0.64, 0.66, 0.69], m: 0.7, r: 0.4 },     // bright aluminium
  steel:   { c: [0.74, 0.75, 0.77], m: 0.85, r: 0.3 },
  black:   { c: [0.06, 0.06, 0.07], m: 0.25, r: 0.5 },
  darkgrey:{ c: [0.20, 0.21, 0.23], m: 0.3, r: 0.5 },
  case:    { c: [0.27, 0.29, 0.32], m: 0.35, r: 0.55 },
  pole:    { c: [0.42, 0.44, 0.47], m: 0.6, r: 0.4 },
  white:   { c: [0.95, 0.95, 0.96], m: 0.1, r: 0.5 },     // arm plinth, breaker bodies, LED diffuser
  lightgrey:{ c: [0.78, 0.80, 0.83], m: 0.3, r: 0.5 },
  blueterm:{ c: [0.35, 0.45, 0.65], m: 0.1, r: 0.6 },
  green:   { c: [0.10, 0.68, 0.25], m: 0.1, r: 0.4 },
  red:     { c: [0.82, 0.10, 0.10], m: 0.1, r: 0.4 },
  blue:    { c: [0.13, 0.32, 0.85], m: 0.1, r: 0.4 },
  yellow:  { c: [0.95, 0.78, 0.10], m: 0.1, r: 0.4 },
  lens:    { c: [0.08, 0.10, 0.18], m: 0.2, r: 0.1 },
  glass:   { c: [0.72, 0.86, 0.95], m: 0.0, r: 0.05, a: 0.25 },
  belt:    { c: [1, 1, 1], m: 0.0, r: 0.9 },
  lamp_green:  { c: [0.04, 0.33, 0.10], m: 0.0, r: 0.3 },
  lamp_yellow: { c: [0.38, 0.30, 0.03], m: 0.0, r: 0.3 },
  cup:     { c: [0.16, 0.17, 0.19], m: 0.0, r: 0.75 },
  lamp_red:    { c: [0.34, 0.04, 0.04], m: 0.0, r: 0.3 },
};
// [module regex, solid-name regex, material]; the first match wins
const RULES = [
  [/^R\dC\d Blue/, /./, 'blue'], [/^R\dC\d Red/, /./, 'red'], [/^R\dC\d Green/, /./, 'green'],
  [/Base-Frame/, /rubber foot/i, 'black'], [/Base-Frame/, /Slotted deck|Deck channel/i, 'deck'], [/Base-Frame/, /./, 'alu'],
  [/Belt-Conveyor/, /Upper PVC belt/i, 'belt'], [/Belt-Conveyor/, /cheek|belt return|Lower PVC|bearing cover|gearbox|Gearmotor|encoder/i, 'black'],
  [/Belt-Conveyor/, /shaft/i, 'steel'], [/Belt-Conveyor/, /./, 'alu'],
  [/Material-Feeder/, /PMMA|lens/i, 'glass'], [/Material-Feeder/, /actuator|rod|paddle/i, 'steel'], [/Material-Feeder/, /detector housing/i, 'black'], [/Material-Feeder/, /./, 'darkgrey'],
  [/Pneumatic-Pump/, /fastener|fitting(?! collar)/i, 'steel'], [/Pneumatic-Pump/, /./, 'black'],
  [/Operator-Buttons/, /Start lens/i, 'green'], [/Operator-Buttons/, /Stop lens/i, 'red'], [/Operator-Buttons/, /Reset lens/i, 'blue'],
  [/Operator-Buttons/, /legend plate/i, 'yellow'], [/Operator-Buttons/, /Emergency stop mushroom/i, 'red'], [/Operator-Buttons/, /neck/i, 'steel'],
  [/Operator-Buttons/, /bezel/i, 'black'], [/Operator-Buttons/, /./, 'lightgrey'],
  [/Signal-Tower/, /Green signal lens/i, 'lamp_green'], [/Signal-Tower/, /Amber signal lens/i, 'lamp_yellow'], [/Signal-Tower/, /Red signal lens/i, 'lamp_red'],
  [/Signal-Tower/, /joint|bezel/i, 'black'], [/Signal-Tower/, /Weather cap|Buzzer/i, 'darkgrey'], [/Signal-Tower/, /./, 'steel'],
  [/Equipment-Cover/, /Clear protective cover/i, 'glass'], [/Equipment-Cover/, /Breaker body/i, 'white'], [/Equipment-Cover/, /Breaker lever/i, 'black'],
  [/Equipment-Cover/, /Terminal block/i, 'blueterm'], [/Equipment-Cover/, /rail/i, 'steel'], [/Equipment-Cover/, /Terminal plate/i, 'darkgrey'], [/Equipment-Cover/, /./, 'alu'],
  [/Vision-Stand/, /Front lens glass/i, 'lens'], [/Vision-Stand/, /Camera mast/i, 'pole'], [/Vision-Stand/, /diffuser/i, 'white'], [/Vision-Stand/, /Focus collar/i, 'steel'], [/Vision-Stand/, /./, 'black'],
  [/Tool-Case/, /clasp|handle (foot|pivot)/i, 'steel'], [/Tool-Case/, /seam|protector|Folding/i, 'black'], [/Tool-Case/, /./, 'case'],
  [/Workpiece-Tray/, /12-pocket|carrier/i, 'black'], [/Workpiece-Tray/, /./, 'alu'],
];
const matFor = (mod, name) => { for (const [m, n, k] of RULES) if (m.test(mod) && n.test(name)) return k; return 'darkgrey'; };

function glb(prims) {
  const bufs = [], views = [], accs = [], gprims = [], mats = [], nodes = [];
  let offset = 0;
  const push = (arr, Type, target) => {
    const t = Type.from(arr); let b = Buffer.from(t.buffer, t.byteOffset, t.byteLength);
    const pad = (4 - (b.length % 4)) % 4; if (pad) b = Buffer.concat([b, Buffer.alloc(pad)]);
    views.push({ buffer: 0, byteOffset: offset, byteLength: t.byteLength, target }); bufs.push(b); offset += b.length; return views.length - 1;
  };
  const meshes = [];
  prims.forEach((p, i) => {
    let mn = [1e9, 1e9, 1e9], mx = [-1e9, -1e9, -1e9];
    for (let k = 0; k < p.pos.length; k += 3) for (let a = 0; a < 3; a++) { mn[a] = Math.min(mn[a], p.pos[k + a]); mx[a] = Math.max(mx[a], p.pos[k + a]); }
    const attrs = {}; const add = (name, view, ct, count, type, extra = {}) => { accs.push({ bufferView: view, componentType: ct, count, type, ...extra }); attrs[name] = accs.length - 1; };
    add('POSITION', push(p.pos, Float32Array, 34962), 5126, p.pos.length / 3, 'VEC3', { min: mn, max: mx });
    add('NORMAL', push(p.nrm, Float32Array, 34962), 5126, p.nrm.length / 3, 'VEC3');
    if (p.uv) add('TEXCOORD_0', push(p.uv, Float32Array, 34962), 5126, p.uv.length / 2, 'VEC2');
    accs.push({ bufferView: push(p.idx, Uint32Array, 34963), componentType: 5125, count: p.idx.length, type: 'SCALAR' });
    const mat = p.mat, pbr = { baseColorFactor: [...mat.c, mat.a || 1], metallicFactor: mat.m, roughnessFactor: mat.r };
    mats.push({ name: p.name, pbrMetallicRoughness: pbr, doubleSided: true, ...(mat.a ? { alphaMode: 'BLEND' } : {}) });
    meshes.push({ name: p.name, primitives: [{ attributes: attrs, indices: accs.length - 1, material: i }] });
    nodes.push({ name: p.name, mesh: i });
  });
  const bin = Buffer.concat(bufs);
  const json = { asset: { version: '2.0', generator: 'convert_station.js' }, scene: 0, scenes: [{ nodes: nodes.map((_, i) => i) }], nodes, meshes, materials: mats, accessors: accs, bufferViews: views, buffers: [{ byteLength: bin.length }] };
  let js = Buffer.from(JSON.stringify(json)); const jp = (4 - (js.length % 4)) % 4; if (jp) js = Buffer.concat([js, Buffer.alloc(jp, 0x20)]);
  const head = Buffer.alloc(12); head.writeUInt32LE(0x46546c67, 0); head.writeUInt32LE(2, 4); head.writeUInt32LE(12 + 8 + js.length + 8 + bin.length, 8);
  const jh = Buffer.alloc(8); jh.writeUInt32LE(js.length, 0); jh.writeUInt32LE(0x4e4f534a, 4);
  const bh = Buffer.alloc(8); bh.writeUInt32LE(bin.length, 0); bh.writeUInt32LE(0x004e4942, 4);
  return Buffer.concat([head, jh, js, bh, bin]);
}


occt.then(o => {
  const solids = JSON.parse(fs.readFileSync(require('path').join(__dirname, 'station_solids.json')));
  const r = o.ReadStepFile(fs.readFileSync(process.argv[2]), { linearUnit: 'millimeter', linearDeflection: parseFloat(process.argv[4] || '0.1'), angularDeflection: 0.2 });
  if (!r.success) { console.error('STEP read failed'); process.exit(1); }
  // module -> mesh indices, from the assembly tree
  const modules = [];
  (function walk(n) { if (n.meshes && n.meshes.length) modules.push([n.name, n.meshes]); (n.children || []).forEach(walk); })(r.root);
  const stepByModule = new Map(solids.modules.filter(m => m.module).map(m => [m.module, m]));
  const base = r.meshes[171].attributes.position.array;
  let mn = [1e9, 1e9, 1e9], mx = [-1e9, -1e9, -1e9];
  for (let k = 0; k < base.length; k += 3) for (let a = 0; a < 3; a++) { mn[a] = Math.min(mn[a], base[k + a]); mx[a] = Math.max(mx[a], base[k + a]); }
  const x0 = (mn[0] + mx[0]) / 2, z0 = (mn[2] + mx[2]) / 2, y0 = 52;      // y0 = station y of arm z = 0 (arm base bottom; the base box mesh 171 is 113 tall, the arm base 109 + 4 mm mounting plate)
  const T = (x, y, z) => [(z - z0) / 1000, (y - y0) / 1000, -(x - x0) / 1000];
  const model = JSON.parse(fs.readFileSync(require('path').join(__dirname, '..', 'web', 'data', 'mg400_model.json')));
  const tr = model.station_tray, yawT = (tr.yaw_deg || 0) * Math.PI / 180, cy = Math.cos(yawT), sy = Math.sin(yawT);
  // tray module -> onto the taught slots: base frame x_r = z_s - z0, y_r = x_s - x0; rigid (yaw, tx, ty), height per solid (uprights stretch, plates move by dz)
  const trayXf = (x, y, z, solid, isNormal) => {
    let xr = z - (isNormal ? 0 : z0), yr = x - (isNormal ? 0 : x0);
    const xr2 = cy * xr - sy * yr, yr2 = sy * xr + cy * yr;
    if (isNormal) return [yr2, y, xr2];
    let dy = 0, yy = y;
    if (/upright/i.test(solid)) yy = 48 + (y - 48) * (122 + tr.dz) / 122;
    else if (/Lower workpiece shelf/i.test(solid)) dy = tr.dz * (66 - 48) / 122;
    else if (!/Tray bottom/i.test(solid)) dy = tr.dz;
    return [yr2 + tr.ty + x0, yy + dy, xr2 + tr.tx + z0];
  };
  const cv = model.station_conveyor || { tx: 0, ty: 0, dz: 0 };         // Belt-Conveyor module -> under the taught bag (base frame: x_r = z_s - z0, y_r = x_s - x0)
  // vacuum tool, flange, gripper plate / pusher bracket: exact CAD placement relative to the J4 flange -> j4_tool.glb (local frame: J4 axis at the wrist pivot height)
  const AXIS_X = -135, AXIS_Z = 120.5, W_Y = 397 + 52.69;
  const TL = (x, y, z) => [(z - AXIS_Z) / 1000, (y - W_Y) / 1000, -(x - AXIS_X) / 1000];
  const toolGroups = new Map(), toolReport = [];
  const groups = new Map(), report = { modules: {}, removed: [] };
  let total = 0, kept = 0;
  const arm = new Set([...Array.from({ length: 15 }, (_, i) => 172 + i)]), tool = new Set([...Array.from({ length: 10 }, (_, i) => 187 + i), 205, 206]);
  for (const [modName, idx] of modules) {
    const step = stepByModule.get(modName);
    if (/^mg400-solidworks/.test(modName)) { /* arm: only the base box (171) is kept, as the plinth */ }
    idx.forEach((mi, k) => {
      const m = r.meshes[mi];
      if (modName === 'Equipment-Cover') { report.removed.push(`${mi} ${modName} (cover removed on request)`); return; }
      if (modName === 'Operator-Buttons') { report.removed.push(`${mi} ${modName} (button box removed on request)`); return; }
      if (/^R\dC\d/.test(modName)) { report.removed.push(`${mi} ${modName} (CAD workpiece)`); return; }
      if (tool.has(mi)) {
        const sn = step && step.solids[k] ? step.solids[k].name : modName;
        const tk = /Part1/.test(modName) ? 'black' : /End-Flange/.test(modName) ? 'lightgrey' : /Wrist adapter|Vacuum port/i.test(sn) ? 'darkgrey' : /cup (skirt|lip)|Bellows/i.test(sn) ? 'cup' : /fitting|collar/i.test(sn) ? 'black' : 'steel';
        if (!toolGroups.has(tk)) toolGroups.set(tk, { name: 'tool_' + tk, mat: MAT[tk], pos: [], nrm: [], idx: [], uv: null });
        const g = toolGroups.get(tk), P = m.attributes.position.array, N = m.attributes.normal.array, b0 = g.pos.length / 3;
        const yaw = /Part1/.test(modName) ? (model.tool_bracket_yaw_deg || 0) * Math.PI / 180 : 0, cy = Math.cos(yaw), sy = Math.sin(yaw);   // bracket turned about the J4 axis (on request)
        const rot = (x, y, z) => [x * cy + z * sy, y, -x * sy + z * cy];
        for (let q = 0; q < P.length; q += 3) { g.pos.push(...rot(...TL(P[q], P[q + 1], P[q + 2]))); g.nrm.push(...rot(N[q + 2], N[q + 1], -N[q])); }
        for (const v of m.index.array) g.idx.push(b0 + v);
        toolReport.push(`${mi} ${modName} / ${sn} -> ${tk}`); return;
      }
      if (arm.has(mi)) { report.removed.push(`${mi} ${modName}`); return; }
      const solidName = mi === 171 ? 'MG400 base (plinth)' : (step && step.solids[k] ? step.solids[k].name : modName);
      let key = mi === 171 ? 'white' : matFor(modName, /^R\dC\d/.test(modName) ? modName : solidName);
      if (/^R\dC\d/.test(modName)) key = matFor(modName, modName);
      const special = key === 'belt' || key.startsWith('lamp_') || key === 'glass' || /^R\dC\d/.test(modName) || mi === 171;
      const name = mi === 171 ? 'plinth' : /^R\dC\d/.test(modName) ? 'wp_' + modName.slice(0, 4) : key.startsWith('lamp_') || key === 'belt' || key === 'glass' ? key : `${modName.replace(/[^A-Za-z0-9]+/g, '_')}__${key}`;
      if (!groups.has(name)) groups.set(name, { name, mat: MAT[key], pos: [], nrm: [], idx: [], uv: key === 'belt' ? [] : null, solids: [] });
      const g = groups.get(name), P = m.attributes.position.array, N = m.attributes.normal.array, b0 = g.pos.length / 3;
      for (let q = 0; q < P.length; q += 3) {
        let px = P[q], py = P[q + 1], pz = P[q + 2], nx = N[q], ny = N[q + 1], nz = N[q + 2];
        if (modName === 'Workpiece-Tray') { [px, py, pz] = trayXf(px, py, pz, solidName, false); [nx, ny, nz] = trayXf(nx, ny, nz, solidName, true); }
        if (modName === 'Belt-Conveyor') { pz += cv.tx; px += cv.ty; py += cv.dz; }
        const p = T(px, py, pz), n = T(nx + x0, ny + y0, nz + z0);
        g.pos.push(...p); g.nrm.push(...n.map(v => v * 1000));
        if (g.uv) g.uv.push(p[2] * -1000 / 40, p[0] * 1000 / 56);
      }
      for (const v of m.index.array) g.idx.push(b0 + v);
      g.solids.push(solidName); total += m.index.array.length / 3; kept++;
      (report.modules[modName] = report.modules[modName] || []).push(`${solidName} -> ${key}`);
    });
  }
  fs.writeFileSync(process.argv[3], glb([...groups.values()]));
  if (process.argv[5]) fs.writeFileSync(process.argv[5], glb([...toolGroups.values()]));
  console.log(JSON.stringify({ meshes_in_step: r.meshes.length, kept, removed: report.removed.length, triangles: total, primitives: groups.size,
    base_axis_station_mm: { x: x0, z: z0, bottom_y: y0 }, removed_parts: report.removed, tool_parts: toolReport,
    colour_assignment: Object.fromEntries(Object.entries(report.modules).map(([k, v]) => [k, v.length])) }, null, 1));
  fs.writeFileSync(process.argv[3] + '.parts.json', JSON.stringify(report.modules, null, 1));
});
