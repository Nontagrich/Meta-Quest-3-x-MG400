// STEP -> one GLB per MG400 link. Usage: node convert_cad.js <MG400-arm.stp> <out dir>
// Reads the STEP file only (never writes next to it). Output: millimetres -> metres, robot frame (base axis at the
// origin, +x forward at J1 = 0 which is -x of the CAD, z up) written Y-up for glTF: (x, y, z)_robot -> (x, z, -y).
// Meshes stay at their CAD ASSEMBLY positions (zero pose: rear arm vertical, forearm horizontal); the pivots are in
// web/data/mg400_model.json and the page moves each link about them.
const fs = require('fs'), path = require('path');
const occt = require('occt-import-js')();

// link -> STEP part names (see the part table printed by this script)
const LINKS = {
  base:       { parts: ['2204132100_1'],                                   color: [0.16, 0.17, 0.19] },
  j1_housing: { parts: ['J2_J3_1'],                                        color: [0.86, 0.87, 0.89] },
  rear_arm:   { parts: ['2205006300202101160001_10'],                      color: [0.93, 0.93, 0.94] },
  crank:      { parts: ['2204159500_22'],                                  color: [0.55, 0.57, 0.60] },
  bar_front:  { parts: ['2205006400-20210110001_8'],                      color: [0.55, 0.57, 0.60] },
  bar_rear:   { parts: ['2204159600_36'],                                  color: [0.55, 0.57, 0.60] },
  elbow_plates:  { parts: ['2205006600--2021010001_9', '2205006700--2021010001_12'], color: [0.80, 0.81, 0.83] },
  forearm:    { parts: ['2205006900-20210110001_4'],                       color: [0.93, 0.93, 0.94] },
  top_bar:    { parts: ['2205007000-20210110001_5'],                       color: [0.55, 0.57, 0.60] },
  wrist:      { parts: ['2205006800-20210110001_17', 'J4_MOTOR_1', '2206058300-1'], color: [0.30, 0.32, 0.36] },
};

function toGl(x, y, z) { return [-x / 1000, z / 1000, y / 1000]; }          // CAD mm -> robot frame -> glTF Y-up metres

function cylinder(r, h, y0, seg = 28) {                                      // procedural tool piece, glTF metres, axis = +Y
  const pos = [], nrm = [], idx = [];
  for (let i = 0; i <= seg; i++) {
    const a = (i / seg) * Math.PI * 2, c = Math.cos(a), s = Math.sin(a);
    pos.push(r * c, y0, r * s, r * c, y0 + h, r * s); nrm.push(c, 0, s, c, 0, s);
  }
  for (let i = 0; i < seg; i++) { const a = i * 2; idx.push(a, a + 1, a + 2, a + 1, a + 3, a + 2); }
  const base = pos.length / 3;                                                // top cap
  pos.push(0, y0 + h, 0); nrm.push(0, 1, 0);
  for (let i = 0; i <= seg; i++) { const a = (i / seg) * Math.PI * 2; pos.push(r * Math.cos(a), y0 + h, r * Math.sin(a)); nrm.push(0, 1, 0); }
  for (let i = 0; i < seg; i++) idx.push(base, base + 2 + i, base + 1 + i);
  const base2 = pos.length / 3;                                               // bottom cap
  pos.push(0, y0, 0); nrm.push(0, -1, 0);
  for (let i = 0; i <= seg; i++) { const a = (i / seg) * Math.PI * 2; pos.push(r * Math.cos(a), y0, r * Math.sin(a)); nrm.push(0, -1, 0); }
  for (let i = 0; i < seg; i++) idx.push(base2, base2 + 1 + i, base2 + 2 + i);
  return { pos, nrm, idx };
}

function glb(primitives) {                                                    // primitives: [{pos, nrm, idx, color, name}]
  const bufs = [], views = [], accs = [], prims = [], mats = [];
  let offset = 0;
  const push = (arr, Type, target) => {
    const t = Type.from(arr); let b = Buffer.from(t.buffer, t.byteOffset, t.byteLength);
    const pad = (4 - (b.length % 4)) % 4; if (pad) b = Buffer.concat([b, Buffer.alloc(pad)]);
    views.push({ buffer: 0, byteOffset: offset, byteLength: t.byteLength, target }); bufs.push(b); offset += b.length;
    return views.length - 1;
  };
  primitives.forEach((p, i) => {
    let mn = [1e9, 1e9, 1e9], mx = [-1e9, -1e9, -1e9];
    for (let k = 0; k < p.pos.length; k += 3) for (let a = 0; a < 3; a++) { mn[a] = Math.min(mn[a], p.pos[k + a]); mx[a] = Math.max(mx[a], p.pos[k + a]); }
    const vp = push(p.pos, Float32Array, 34962), vn = push(p.nrm, Float32Array, 34962), vi = push(p.idx, Uint32Array, 34963);
    accs.push({ bufferView: vp, componentType: 5126, count: p.pos.length / 3, type: 'VEC3', min: mn, max: mx });
    accs.push({ bufferView: vn, componentType: 5126, count: p.nrm.length / 3, type: 'VEC3' });
    accs.push({ bufferView: vi, componentType: 5125, count: p.idx.length, type: 'SCALAR' });
    mats.push({ name: p.name, pbrMetallicRoughness: { baseColorFactor: [...p.color, 1], metallicFactor: 0.25, roughnessFactor: 0.6 }, doubleSided: true });
    prims.push({ attributes: { POSITION: accs.length - 3, NORMAL: accs.length - 2 }, indices: accs.length - 1, material: i });
  });
  const bin = Buffer.concat(bufs);
  const json = { asset: { version: '2.0', generator: 'convert_cad.js' }, scene: 0, scenes: [{ nodes: [0] }],
    nodes: [{ name: 'link', mesh: 0 }], meshes: [{ primitives: prims }], materials: mats, accessors: accs, bufferViews: views,
    buffers: [{ byteLength: bin.length }] };
  let js = Buffer.from(JSON.stringify(json)); const jp = (4 - (js.length % 4)) % 4; if (jp) js = Buffer.concat([js, Buffer.alloc(jp, 0x20)]);
  const head = Buffer.alloc(12); head.writeUInt32LE(0x46546c67, 0); head.writeUInt32LE(2, 4); head.writeUInt32LE(12 + 8 + js.length + 8 + bin.length, 8);
  const jh = Buffer.alloc(8); jh.writeUInt32LE(js.length, 0); jh.writeUInt32LE(0x4e4f534a, 4);
  const bh = Buffer.alloc(8); bh.writeUInt32LE(bin.length, 0); bh.writeUInt32LE(0x004e4942, 4);
  return Buffer.concat([head, jh, js, bh, bin]);
}

occt.then(o => {
  const r = o.ReadStepFile(fs.readFileSync(process.argv[2]), { linearUnit: 'millimeter', linearDeflection: 0.15, angularDeflection: 0.25 });
  if (!r.success) { console.error('STEP read failed'); process.exit(1); }
  const byName = new Map(r.meshes.map(m => [m.name, m]));
  const out = process.argv[3]; fs.mkdirSync(out, { recursive: true });
  const used = new Set(), report = {};
  for (const [link, def] of Object.entries(LINKS)) {
    const prims = def.parts.map((n, i) => {
      const m = byName.get(n); if (!m) throw new Error('missing STEP part ' + n); used.add(n);
      const P = m.attributes.position.array, N = m.attributes.normal.array, pos = [], nrm = [];
      for (let k = 0; k < P.length; k += 3) { pos.push(...toGl(P[k], P[k + 1], P[k + 2])); nrm.push(...toGl(N[k], N[k + 1], N[k + 2]).map((v, j) => v * 1000)); }
      return { pos, nrm, idx: Array.from(m.index.array), color: def.color, name: n };
    });
    fs.writeFileSync(path.join(out, link + '.glb'), glb(prims));
    report[link] = { parts: def.parts, triangles: prims.reduce((a, p) => a + p.idx.length / 3, 0) };
  }
  // J4 link: procedural flange + suction tool (the CAD is "arm only", it has no end effector). Local frame: origin = the
  // J4 axis at the wrist pivot height; the page places the group on the TCP axis. Lengths in metres.
  const model = JSON.parse(fs.readFileSync(path.join(__dirname, '..', 'web', 'data', 'mg400_model.json')));
  const below = (model.tool.below_wrist - model.user_frame_z) / 1000;             // wrist pivot -> suction tip
  const flange = cylinder(0.030, 0.012, -0.045), shaft = cylinder(0.008, below - 0.045 - 0.020, -below + 0.020), cup = cylinder(0.016, 0.020, -below);
  const marker = { pos: [0.026, -0.040, -0.004, 0.044, -0.040, -0.004, 0.044, -0.040, 0.004, 0.026, -0.040, 0.004], nrm: [0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1, 0], idx: [0, 1, 2, 0, 2, 3] };
  if (false) fs.writeFileSync(path.join(out, "j4_tool.glb"), glb([ // superseded: j4_tool.glb now comes from convert_station.js (CAD vacuum tool, flange and bracket)
    { ...flange, color: [0.30, 0.32, 0.36], name: 'flange' }, { ...shaft, color: [0.70, 0.71, 0.73], name: 'shaft' },
    { ...cup, color: [0.95, 0.45, 0.10], name: 'suction_cup' }, { ...marker, color: [1.0, 0.2, 0.2], name: 'j4_marker' }]));
  report.j4_tool = { parts: ['procedural flange + suction tool'], tool_below_wrist_m: below };
  const left = r.meshes.map(m => m.name).filter(n => !used.has(n));
  console.log(JSON.stringify(report, null, 1)); if (left.length) console.log('STEP parts not used:', left);
});
