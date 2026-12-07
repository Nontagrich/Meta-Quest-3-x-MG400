// MG400 Digital Twin - read-only view. Listens to ws://<host>:8765 (robot_server.py state stream); never sends anything.
import * as THREE from 'three';
import { GLTFLoader } from 'three/addons/loaders/GLTFLoader.js';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { MG400 } from './kin.js';

const params = new URLSearchParams(location.search);
const WS_URL = params.get('ws') || `ws://${location.hostname || 'localhost'}:${params.get('wsport') || 8765}`;
const DEMO = params.get('demo') === '1';
const TRAIL_SECONDS = 10, OFFLINE_AFTER_MS = 3000, SMOOTH_TAU = 0.09;
const $ = id => document.getElementById(id);
const STATE_COLOR = { present: 0x2fbf9a, picking: 0xf5a623, picked: 0x39414c, failed: 0xef5350 };

// ---------------------------------------------------------------- scene
const canvas = $('canvas');
const renderer = new THREE.WebGLRenderer({ canvas, antialias: true });
renderer.setPixelRatio(Math.min(devicePixelRatio, 2));
renderer.shadowMap.enabled = true; renderer.shadowMap.type = THREE.PCFSoftShadowMap;
const scene = new THREE.Scene();
scene.background = new THREE.Color(0x12151a);
const camera = new THREE.PerspectiveCamera(45, 1, 0.01, 10);
const controls = new OrbitControls(camera, canvas);
const TARGET = new THREE.Vector3(0.2, 0.06, -0.12);
const VIEWS = { iso: [1.35, 1.2, -0.95], top: [0.16, 1.6, -0.139], side: [0.16, 0.35, 1.45], station: [1.6, 1.15, -1.3] };   // station = the camera of Station.png
const VIEW_FOV = { station: 30 };
function setView(name) { const asp = camera.aspect || 1.3, k = asp >= 1.6 ? 0.82 : asp > 1.2 ? 0.92 : 1.0; const v = VIEWS[name].map((c, i) => name === 'top' && i !== 1 ? c : TARGET.getComponent(i) + (c - TARGET.getComponent(i)) * k); camera.position.set(...v); camera.fov = VIEW_FOV[name] || 45; camera.updateProjectionMatrix(); controls.target.copy(TARGET); camera.up.set(0, 1, 0); if (name === 'top') camera.up.set(0, 0, -1); controls.update(); }
document.querySelectorAll('#view-tools button[data-view]').forEach(b => b.onclick = () => setView(b.dataset.view));
setView('iso');
$('reset-view').onclick = () => setView('iso');
const hemi = new THREE.HemisphereLight(0xffffff, 0x8e97a6, 1.15); scene.add(hemi);
const sun = new THREE.DirectionalLight(0xffffff, 2.2); sun.position.set(1.0, 1.9, 0.7); sun.target.position.set(0.2, 0, -0.12); scene.add(sun, sun.target);
sun.castShadow = true; sun.shadow.mapSize.set(2048, 2048); Object.assign(sun.shadow.camera, { left: -0.85, right: 0.85, top: 0.85, bottom: -0.85, near: 0.2, far: 5 });
sun.shadow.bias = -0.0004; sun.shadow.normalBias = 0.004; sun.shadow.radius = 4;
const fill = new THREE.DirectionalLight(0xdbe6ff, 0.7); fill.position.set(-1, 1.2, -0.8); scene.add(fill);
const table = new THREE.Mesh(new THREE.BoxGeometry(1.1, 0.02, 0.9), new THREE.MeshStandardMaterial({ color: 0x20262e, roughness: 0.9 }));
table.position.set(0.12, -0.01, -0.12); table.visible = false; scene.add(table);
const grid = new THREE.GridHelper(1.0, 20, 0x3a4452, 0x2a313b); grid.position.set(0.12, 0.001, -0.12); grid.visible = false; scene.add(grid);
const axes = new THREE.AxesHelper(0.08); axes.position.y = 0.002; scene.add(axes);
function resize() { const r = canvas.parentElement.getBoundingClientRect(); renderer.setSize(r.width, r.height, false); camera.aspect = r.width / r.height; camera.updateProjectionMatrix(); }
addEventListener('resize', resize); resize(); setView('iso');

function sprite(text, color = '#e6e9ee', scale = 0.05) {
  const c = document.createElement('canvas'); c.width = 256; c.height = 64; const g = c.getContext('2d');
  g.font = 'bold 34px system-ui'; g.textAlign = 'center'; g.textBaseline = 'middle'; g.fillStyle = 'rgba(18,21,26,.7)';
  g.fillRect(0, 8, 256, 48); g.fillStyle = color; g.fillText(text, 128, 33);
  const s = new THREE.Sprite(new THREE.SpriteMaterial({ map: new THREE.CanvasTexture(c), depthTest: false, transparent: true }));
  s.scale.set(scale * 4, scale, 1); s.renderOrder = 10; return s;
}

// ---------------------------------------------------------------- model + robot
let kin = null, yaw = null, armBase = null; const links = {};
const robotRoot = new THREE.Group(); scene.add(robotRoot);
const loader = new GLTFLoader();
const loadGlb = name => new Promise((res, rej) => loader.load(`models/${name}.glb`, g => res(g.scene), undefined, rej));
const targetJoints = [0, 0, 0, 0], shownJoints = [0, 0, 0, 0];
let jointsFromIk = false;

async function buildRobot() {
  const model = await (await fetch('data/mg400_model.json')).json();
  kin = new MG400(model);
  armBase = await loadGlb('base'); robotRoot.add(armBase);
  yaw = new THREE.Group(); robotRoot.add(yaw);
  yaw.add(await loadGlb('j1_housing'));
  const zero = kin.links([0, 0, 0, 0]);
  for (const name of ['rear_arm', 'crank', 'bar_front', 'bar_rear', 'elbow_plates', 'forearm', 'top_bar', 'wrist']) {
    const group = new THREE.Group(), mesh = await loadGlb(name), p0 = zero[name].pivot0;
    mesh.position.set(-p0[0] / 1000, -p0[1] / 1000, 0); group.add(mesh); yaw.add(group); links[name] = group;
  }
  const tool = new THREE.Group(); tool.add(await loadGlb('j4_tool')); yaw.add(tool); links.tool = tool;
  tcpMarker = new THREE.Mesh(new THREE.SphereGeometry(0.006, 16, 12), new THREE.MeshBasicMaterial({ color: 0xff3d71 })); scene.add(tcpMarker);
  robotRoot.traverse(o => { if (o.isMesh) { o.castShadow = true; o.receiveShadow = true; } });
  applyJoints(shownJoints);
}
let tcpMarker = null;

function applyJoints(j) {
  if (!kin) return;
  yaw.rotation.y = j[0] * Math.PI / 180;
  const L = kin.links(j);
  for (const [name, g] of Object.entries(links)) {
    const l = L[name]; g.position.set(l.pivot[0] / 1000, l.pivot[1] / 1000, 0); g.rotation.z = -(l.angle || 0);
  }
  links.tool.rotation.y = j[3] * Math.PI / 180;
}
const toGl = (b) => new THREE.Vector3(b[0] / 1000, b[2] / 1000, -b[1] / 1000);          // robot base frame mm -> scene
const userToGl = (p) => toGl(kin.userToBase(p[0], p[1], p[2]));

// ---------------------------------------------------------------- TCP trail (last 10 s)
const TRAIL_MAX = 900, trail = [], trailPos = new Float32Array(TRAIL_MAX * 3), trailCol = new Float32Array(TRAIL_MAX * 3);
const trailGeo = new THREE.BufferGeometry();
trailGeo.setAttribute('position', new THREE.BufferAttribute(trailPos, 3)); trailGeo.setAttribute('color', new THREE.BufferAttribute(trailCol, 3));
const trailLine = new THREE.Line(trailGeo, new THREE.LineBasicMaterial({ vertexColors: true })); trailLine.frustumCulled = false; scene.add(trailLine);
let trailOn = (localStorage.getItem('twin.trail') ?? '1') === '1';
function applyTrail() { $('trail-toggle').textContent = 'Trail: ' + (trailOn ? 'on' : 'off'); $('trail-toggle').classList.toggle('on', trailOn); trailLine.visible = trailOn; if (!trailOn) { trail.length = 0; updateTrail(performance.now()); } }
$('trail-toggle').onclick = () => { trailOn = !trailOn; localStorage.setItem('twin.trail', trailOn ? '1' : '0'); applyTrail(); };
applyTrail();
function pushTrail(now) {
  const p = userToGl(kin.forward(shownJoints)), last = trail[trail.length - 1];
  if (trailOn && (!last || last.p.distanceTo(p) > 0.0004)) { trail.push({ t: now, p }); if (trail.length > TRAIL_MAX) trail.shift(); }
  tcpMarker.position.copy(p);
}
function updateTrail(now) {
  while (trail.length && now - trail[0].t > TRAIL_SECONDS * 1000) trail.shift();
  trail.forEach((q, i) => {
    const age = Math.min(1, (now - q.t) / (TRAIL_SECONDS * 1000)), k = 1 - age;
    trailPos.set([q.p.x, q.p.y, q.p.z], i * 3); trailCol.set([1 * k + .15, .35 * k + .1, .2 * k + .1], i * 3);
  });
  trailGeo.setDrawRange(0, trail.length); trailGeo.attributes.position.needsUpdate = true; trailGeo.attributes.color.needsUpdate = true;
}

// ---------------------------------------------------------------- taught points: tray, bow, drop, push
const world = new THREE.Group(); scene.add(world);
let slotNodes = {}, lastTray = null, hitMeshes = [], labelDefs = [];
function clearWorld() { while (world.children.length) world.remove(world.children[0]); slotNodes = {}; bowObj = null; hitMeshes = []; labelDefs = []; $('labels').innerHTML = ''; }
function addLabel(text, pos, cls = '', lift = 0.035) { const el = document.createElement('div'); el.className = 'lab ' + cls; el.textContent = text; $('labels').append(el); labelDefs.push({ el, pos: pos.clone().add(new THREE.Vector3(0, lift, 0)) }); }
function lineBetween(a, b, color) { return new THREE.Line(new THREE.BufferGeometry().setFromPoints([a, b]), new THREE.LineBasicMaterial({ color })); }
function gemGeometry(shape, w, h) {                                     // round brilliant / emerald (step) cut, faceted, small
  const r = w / 2, prof = [[0, -h / 2], [r, h * 0.05], [r, h * 0.18], [r * 0.62, h / 2], [0, h / 2]].map(([x, y]) => new THREE.Vector2(x, y));
  const geo = new THREE.LatheGeometry(prof, shape === 'emerald' ? 8 : 12);
  if (shape === 'emerald') { geo.rotateY(Math.PI / 8); geo.scale(1, 1, 0.7); }
  return geo;
}
function buildMarkers(h) {
  clearWorld();
  const slots = Object.entries(h.slots || {}).map(([n, p]) => [Number(n), userToGl(p)]);
  if (slots.length) {
    const g = kin.m.gem || {}, gh = (g.height_mm || 10) / 1000, gw = (g.width_mm || 14) / 1000;
    const xs = slots.map(s => s[1].x), zs = slots.map(s => s[1].z), yTop = Math.min(...slots.map(s => s[1].y));
    addLabel('Gem tray', new THREE.Vector3((Math.max(...xs) + Math.min(...xs)) / 2, yTop - gh, (Math.max(...zs) + Math.min(...zs)) / 2), 'g', 0.075);
    for (const [n, p] of slots) {
      const [shape, col] = (g.slots && g.slots[n]) || ['round', '#2fbf9a'];
      const gem = new THREE.Mesh(gemGeometry(shape, gw, gh), new THREE.MeshStandardMaterial({ color: col, emissive: col, emissiveIntensity: 0.18, metalness: 0.15, roughness: 0.12, flatShading: true }));
      gem.userData.base = col; gem.position.set(p.x, p.y - gh / 2, p.z);        // the gem top is where the suction cup touches (taught z)
      const hit = new THREE.Mesh(new THREE.SphereGeometry(0.016), new THREE.MeshBasicMaterial({ visible: false })); hit.position.set(p.x, p.y - gh / 2, p.z); hit.userData.slot = n;
      world.add(gem, hit); slotNodes[n] = gem; hitMeshes.push(hit);
    }
  }
  const pt = (name) => h.points && h.points[name] && h.points[name].pose;
  const mark = (pose, text, color, size, cls = '', lift = 0.04) => {
    if (!pose) return null; const p = userToGl(pose), g = new THREE.Group(); g.position.copy(p);
    const m = new THREE.Mesh(new THREE.BoxGeometry(...size), new THREE.MeshStandardMaterial({ color, roughness: 0.5 })); m.position.y = -size[1] / 2 - 0.004; g.add(m);
    addLabel(text, p, cls, lift); world.add(g); return m;
  };
  buildBow(h);
  if (h.drop) addLabel('Gem drop', userToGl(h.drop), 'b', 0.03);                                 // the gems fall into the gift bag standing here
  if (pt('push_ready') && pt('push_end')) {
    const b = userToGl(pt('push_end'));                               // label only: the green push_ready -> push_end line was removed on request
    addLabel('Lid push', b, 'g', 0.05);
  }
  lastTray = null; updateTrayVisuals(h.tray);
}
// ---- gift bag (kraft paper shopping bag: two wide panels, side gussets, twisted rope handles, open top) on the belt, brown ribbon bow, magnet close,
// conveyor run. Placement from the taught points of the hello message and the belt (`bag.belt_gl_mm`): the bag (W = gusset depth across the belt,
// D = panel width along it) stands on the belt under the `drop` point. Close: magnets sit inside the top of both wide panels; during the lid push the
// bracket head pushes the upper part of the arm-side panel (above the fold line) toward the far panel; once it is `snap_at` of the way the magnets
// pull both panel tops together (they meet in the middle, the gussets tuck in). The bow is snapped onto the arm-side panel below the fold line.
const props = new THREE.Group(); scene.add(props);                                                  // bag + bow: always visible (not part of the taught-marker toggle)
let bagG = null, bag = null, bowObj = null, bowMode = 'supply', bowPoses = null, bagCfg = null, push = null, lastOrder = null, bowSnap = null;
const kraft = () => new THREE.MeshStandardMaterial({ color: (bagCfg && bagCfg.color) || '#b8956a', roughness: 0.95, metalness: 0, side: THREE.DoubleSide });
const bagDims = () => { const [W, D, H] = bagCfg.size_mm.map(v => v / 1000), F = (bagCfg.fold_mm || 20) / 1000; return { W, D, H, F, yf: H - F, meet: Math.asin(Math.min(1, W / 2 / F)) }; };
function makeRope(len, mat) {                                                                              // twisted paper rope handle: an arch with a slight twist ripple
  const pts = []; for (let k = 0; k <= 24; k++) { const a = Math.PI * k / 24; pts.push(new THREE.Vector3(Math.cos(a) * len * 0.42, Math.sin(a) * len, 0)); }
  return new THREE.Mesh(new THREE.TubeGeometry(new THREE.CatmullRomCurve3(pts), 40, 0.0013, 6), mat);
}
function makeBag() {
  const { W, D, H, F, yf } = bagDims(), g = new THREE.Group(), mat = kraft(), dark = new THREE.MeshStandardMaterial({ color: 0x5a4128, roughness: 1, side: THREE.DoubleSide });
  const rope = new THREE.MeshStandardMaterial({ color: bagCfg.rope_color || '#a98a5f', roughness: 0.9 }), crease = new THREE.MeshStandardMaterial({ color: 0x8f7048, roughness: 1 });
  const body = new THREE.Mesh(new THREE.BoxGeometry(W, yf, D), [mat, mat, dark, mat, mat, mat]); body.position.y = yf / 2; g.add(body);   // lower body; its top face = the dark inside
  for (const yy of [0.035, 0.12]) { const c = new THREE.Mesh(new THREE.BoxGeometry(W + 0.0008, 0.0008, D + 0.0008), crease); c.position.y = yf * yy + 0.004; g.add(c); }   // bottom fold lines
  const sections = [];
  for (const sgn of [-1, 1]) {                                                                             // -1 = arm-side panel, +1 = far panel: upper part above the fold line
    const piv = new THREE.Group(); piv.position.set(sgn * W / 2, yf, 0); g.add(piv);
    const panel = new THREE.Mesh(new THREE.PlaneGeometry(D, F), mat); panel.rotation.y = Math.PI / 2; panel.position.y = F / 2; piv.add(panel);
    const zig = new THREE.Mesh(new THREE.BoxGeometry(0.0006, 0.0012, D), crease); zig.position.y = F; piv.add(zig);       // serrated top edge
    const hd = new THREE.Group(), hin = new THREE.Group(); hd.position.set(-sgn * 0.0012, F - 0.012, 0); hin.rotation.y = Math.PI / 2; hin.add(makeRope((bagCfg.handle_mm || 40) / 1000, rope)); hd.add(hin); piv.add(hd);   // hd tilts about z, hin turns the arch into the panel plane
    sections.push({ piv, hd, sgn });
  }
  const gus = [-1, 1].map(sz => { const geo = new THREE.BufferGeometry(); geo.setAttribute('position', new THREE.BufferAttribute(new Float32Array(18), 3)); const m = new THREE.Mesh(geo, mat); m.userData.sz = sz; g.add(m); return m; });
  g.userData = { sections, gus, s: 0, flapP: 0, hasBow: false, n: 0 };
  g.traverse(o => { if (o.isMesh) { o.castShadow = true; o.receiveShadow = true; } });
  return g;
}
// p = closure 0..1: the arm-side panel top is pushed in by p * meet; at 1 (magnets attached) both tops meet in the middle and the handles lie flat
function setFlap(g, p) { g.userData.flapP = p; }                                                     // target; animBag draws it
// close animation: the arm-side panel top follows the push (fast ease), then at the magnet snap the far panel swings in (ease-out with a small
// overshoot as the magnets clack together), and only after the tops meet the handles fold down over the top
const easeK = (x, t, k, dt) => x + (t - x) * Math.min(1, k * dt);
function animBag(g, dt) {
  const ud = g.userData, { meet } = bagDims(), T = (bagCfg.close_anim_s || 0.45), p = ud.flapP;
  if (!ud.an) ud.an = { n: 0, f: 0, fv: 0, h: 0 };
  const a = ud.an, tN = p >= 1 ? meet : p * meet, tF = p >= 1 ? meet : 0;
  if (dt >= 1e3) { a.n = tN; a.f = tF; a.fv = 0; a.h = p >= 1 ? 1 : 0; }
  else if (dt > 0) {
    a.n = easeK(a.n, tN, 14, dt);
    const w = 2 * Math.PI / T;
    for (let r = dt; r > 1e-6; r -= 1 / 120) {                                                                // damped spring, small fixed steps (frames may be throttled)
      const h = Math.min(r, 1 / 120), acc = w * w * (tF - a.f) - 2 * 0.55 * w * a.fv; a.fv += acc * h; a.f += a.fv * h;   // snap with a little overshoot
      if (a.f > meet * 1.06) { a.f = meet * 1.06; a.fv = -Math.abs(a.fv) * 0.3; }
    }
    a.h = easeK(a.h, p >= 1 && a.f > meet * 0.92 ? 1 : 0, 1 / T * 2.2, dt);
  }
  if (ud.drawn && Math.abs(ud.drawn[0] - a.n) + Math.abs(ud.drawn[1] - a.f) + Math.abs(ud.drawn[2] - a.h) < 1e-5) return;
  ud.drawn = [a.n, a.f, a.h]; drawBagTop(g, Math.min(a.n, meet * 1.06), Math.max(0, Math.min(a.f, meet * 1.06)), a.h);
}
function drawBagTop(g, aNear, aFar, hf) {
  const { W, D, F, yf } = bagDims(), ud = g.userData;
  for (const sec of ud.sections) {
    const a = sec.sgn < 0 ? aNear : aFar; sec.piv.rotation.z = sec.sgn < 0 ? -a : a;
    sec.hd.rotation.z = hf * (sec.sgn < 0 ? -1 : 1) * (Math.PI / 2 - a) * 0.95;                                     // closed: handles folded down over the top
  }
  const tN = [-W / 2 + F * Math.sin(aNear), yf + F * Math.cos(aNear)], tF = [W / 2 - F * Math.sin(aFar), yf + F * Math.cos(aFar)];
  for (const m of ud.gus) {                                                                                // gusset tops: a quad between the fold line and both panel tops, tucked in a little
    const z = m.userData.sz * D / 2, zin = z - m.userData.sz * Math.min(D * 0.25, (F * Math.sin(aNear) + F * Math.sin(aFar)) * 0.5), pos = m.geometry.attributes.position;
    const v = [[-W / 2, yf, z], [W / 2, yf, z], [tF[0], tF[1], zin], [-W / 2, yf, z], [tF[0], tF[1], zin], [tN[0], tN[1], zin]];
    v.forEach((q, k) => pos.setXYZ(k, q[0], q[1], q[2])); pos.needsUpdate = true; m.geometry.computeVertexNormals(); m.geometry.computeBoundingSphere();
  }
}
function placeBagAt(g, s) { g.userData.s = s; g.position.set(bagG.x, bagG.y, bagG.z - s); }               // s = metres travelled toward the tower end (-z)
function spawnBag() {                                                                                      // a fresh empty bag at the feeder / arm end of the belt
  for (const f of gemFall) props.remove(f.mesh); gemFall = [];
  if (bag) { if (bowObj && bowObj.parent === bag) { props.attach(bowObj); bowObj.visible = false; bowMode = 'gone'; } props.remove(bag); }
  bag = makeBag(); props.add(bag); setFlap(bag, 0); animBag(bag, 1e9); placeBagAt(bag, 0);
}
function makeBow() {
  const [bw, bh, bd] = (kin.m.bow.size_mm || [30, 22, 8]).map(v => v / 1000), g = new THREE.Group();
  const m = new THREE.MeshStandardMaterial({ color: kin.m.bow.color || '#6b3f22', roughness: 0.5, metalness: 0.05, side: THREE.DoubleSide });
  const knot = new THREE.Mesh(new THREE.BoxGeometry(bw * 0.17, bh * 0.28, bd), m); g.add(knot);
  for (const sgn of [-1, 1]) {
    const loop = new THREE.Mesh(new THREE.TorusGeometry(bh * 0.27, bd * 0.2, 5, 10), m); loop.scale.x = 1.15; loop.position.set(sgn * bw * 0.28, bh * 0.1, 0); loop.rotation.z = sgn * 0.12; g.add(loop);
    const tail = new THREE.Mesh(new THREE.BoxGeometry(bw * 0.12, bh * 0.5, bd * 0.35), m); tail.position.set(sgn * bw * 0.1, -bh * 0.3, 0); tail.rotation.z = sgn * 0.35; g.add(tail);
  }
  g.userData.h = bh; g.traverse(o => { if (o.isMesh) { o.castShadow = true; } });
  return g;
}
function buildBow(h) {
  while (props.children.length) props.remove(props.children[0]);
  gemCarry = null; gemFall = []; lastPickSlot = null;
  bag = null; bowObj = null; bowPoses = null; bowMode = 'supply'; bagCfg = kin.m.bag; push = null; lastOrder = null; bowSnap = null; prevTrayBow = null;
  const pt = (n) => h.points && h.points[n] && h.points[n].pose, pick = pt('bow_pick'), place = pt('bow_place'), drop = pt('drop');
  if (!pick || !place || !bagCfg) return;
  const [W, D, H] = bagCfg.size_mm.map(v => v / 1000), Bp = userToGl(place), ov = (bagCfg.overhang_mm || 0) / 1000;
  const belt = bagCfg.belt_gl_mm || { x_min: 281, x_max: 337, z_min: -394, z_max: 104, top: 94 }, bm = k => belt[k] / 1000;
  const T = drop ? userToGl(drop) : Bp, cl = THREE.MathUtils.clamp;
  const gm = ((kin.m.gem && kin.m.gem.width_mm) || 14) / 2000 + 0.003;
  let bx = bagCfg.align === 'bow_face' ? Bp.x + (kin.m.bow.face === 'arm' ? W / 2 : -W / 2) : T.x;       // bow_face: the bow panel (arm-side or far) as close to bow_place x as allowed
  bx = cl(bx, T.x - W / 2 + gm, T.x + W / 2 - gm);                                                            // the gem still falls into the opening
  bagG = { x: cl(bx, bm('x_min') + W / 2 - ov, bm('x_max') - W / 2 + ov), z: cl(T.z, bm('z_min') + D / 2, bm('z_max') - D / 2), y: bm('top') };   // on the belt
  bagCfg.run_m = Math.max(0, bagG.z - (bm('z_min') + D / 2 + (bagCfg.end_margin_mm || 8) / 1000));              // to the tower (motor) end
  if (pt('push_ready') && pt('push_end')) push = { a: userToGl(pt('push_ready')), b: userToGl(pt('push_end')) };
  bowObj = makeBow(); props.add(bowObj);
  const hb = bowObj.userData.h, bwid = kin.m.bow.size_mm[0] / 1000, bd = kin.m.bow.size_mm[2] / 1000;
  // bow snap: the bag face nearest bow_place (bag local frame), the point of it nearest bow_place, inside the face and below the top edge
  const L = Bp.clone().sub(new THREE.Vector3(bagG.x, bagG.y, bagG.z)), faces = [
    { n: new THREE.Vector3(1, 0, 0), d: W / 2, u: 'z', hu: D / 2, ry: Math.PI / 2 }, { n: new THREE.Vector3(-1, 0, 0), d: W / 2, u: 'z', hu: D / 2, ry: -Math.PI / 2 },
    { n: new THREE.Vector3(0, 0, 1), d: D / 2, u: 'x', hu: W / 2, ry: 0 }, { n: new THREE.Vector3(0, 0, -1), d: D / 2, u: 'x', hu: W / 2, ry: Math.PI }];
  const toArm = new THREE.Vector3(-bagG.x, 0, -bagG.z).normalize();                                                         // the arm base is at the GL origin
  const armFace = faces.reduce((a, f) => (f.n.dot(toArm) > a.n.dot(toArm) ? f : a));
  for (const f of (kin.m.bow.face === 'arm' ? [armFace] : faces)) {                                                         // face: 'arm' = the arm-side face, else the face nearest bow_place
    const p = f.n.clone().multiplyScalar(f.d); p[f.u] = cl(L[f.u], -f.hu + bwid / 2, f.hu - bwid / 2); p.y = cl(L.y, hb / 2 + 0.005, H - (bagCfg.fold_mm || 20) / 1000 - hb / 2 - 0.004);
    const q = p.clone(); q[f.u] = cl(L[f.u], -f.hu, f.hu); q.y = cl(L.y, 0, H); const dist = L.distanceTo(q);
    if (!bowSnap || dist < bowSnap.dist) bowSnap = { pos: p.add(f.n.clone().multiplyScalar(bd / 2)), ry: f.ry, dist };
  }
  const sup = userToGl(pick); bowPoses = { supply: sup.clone().add(new THREE.Vector3(0, -hb / 2, 0)) };
  bowObj.position.copy(bowPoses.supply); bowObj.rotation.set(0, bowSnap.ry, 0);
  spawnBag(); addLabel('Bow supply', sup, '', 0.05); addLabel('Gift bag', new THREE.Vector3(bagG.x, bagG.y + H, bagG.z), 'b', 0.05);
}
function stickBow() {                                                                                      // bow snapped onto the bag face nearest bow_place; it stays there
  props.add(bowObj); bag.add(bowObj); bowObj.position.copy(bowSnap.pos); bowObj.rotation.set(0, bowSnap.ry, 0); bowObj.visible = true;
  bag.userData.hasBow = true; bowMode = 'placed';
}
// ---- a picked gem hangs under the cup, and falls into the bag when the valve releases it
let gemCarry = null, gemFall = [], lastPickSlot = null;
function makeGem(n) {
  const g = kin.m.gem || {}, gw = (g.width_mm || 14) / 1000, gh = (g.height_mm || 10) / 1000, [shape, col] = (g.slots && g.slots[n]) || ['round', '#2fbf9a'];
  const m = new THREE.Mesh(gemGeometry(shape, gw, gh), new THREE.MeshStandardMaterial({ color: col, emissive: col, emissiveIntensity: 0.18, metalness: 0.15, roughness: 0.12, flatShading: true }));
  m.castShadow = true; m.userData.h = gh; return m;
}
function updateGems(s, tcp, valve, dt) {
  const step = s.step || '', m = /^picking P(\d)/.exec(step);
  if (m) lastPickSlot = m[1];
  if (!gemCarry && valve === 'vacuum' && (step === 'to drop' || /^release P/.test(step)) && lastPickSlot) { gemCarry = makeGem(lastPickSlot); props.add(gemCarry); }
  if (gemCarry && valve === 'vacuum') gemCarry.position.set(tcp.x, tcp.y - gemCarry.userData.h / 2, tcp.z);
  else if (gemCarry) { gemFall.push({ mesh: gemCarry, vy: 0 }); gemCarry = null; lastPickSlot = null; }                       // released: it falls
  const floor = bagG.y + 0.006 + bag.userData.n * 0.004;
  for (const f of gemFall.slice()) {
    f.vy -= 9.81 * dt; f.mesh.position.y += f.vy * dt; f.mesh.rotation.x += dt * 6; f.mesh.rotation.z += dt * 4;
    if (f.mesh.position.y - f.mesh.userData.h / 2 <= floor) {                                                                // landed inside the bag (clamped into its opening)
      const D = bagCfg.size_mm[1] / 1000, W = bagCfg.size_mm[0] / 1000, p = f.mesh.position;
      p.x = THREE.MathUtils.clamp(p.x, bag.position.x - W / 2 + 0.01, bag.position.x + W / 2 - 0.01); p.z = THREE.MathUtils.clamp(p.z, bag.position.z - D / 2 + 0.01, bag.position.z + D / 2 - 0.01); p.y = floor + f.mesh.userData.h / 2;
      f.mesh.rotation.set(0, 0, 0); bag.attach(f.mesh); bag.userData.n++; gemFall.splice(gemFall.indexOf(f), 1);
    }
  }
}
let bowT = 0, prevTrayBow = null;
function updateBow(s) {
  if (!bowObj || !bag || !s || !s.tray) return;
  const nowT = performance.now(), dt = bowT ? Math.min(1, (nowT - bowT) / 1000) : 0; bowT = nowT;                 // wall-clock dt (the frame loop may be throttled)
  const valve = s.do && s.do.valve, tcp = userToGl(s.tcp || kin.forward(shownJoints)), label = s.step_label || '';
  updateGems(s, tcp, valve, dt);
  // new order / tray reset -> fresh bag (and the bow goes back to the supply on a reset)
  const dirty = bag.userData.s > 0.001 || bag.userData.flapP > 0 || bag.userData.hasBow || bag.userData.n > 0;
  if (s.order_id && s.order_id !== lastOrder) { if (lastOrder !== null && dirty) spawnBag(); lastOrder = s.order_id; }
  const bowRefilled = s.tray.bow === 'present' && prevTrayBow === 'used'; prevTrayBow = s.tray.bow;              // the server marks the bow used only at its release, so a reset is used -> present
  if (bowRefilled && (bowMode === 'placed' || bowMode === 'gone')) {
    bowMode = 'supply'; props.attach(bowObj); bowObj.visible = true; bowObj.position.copy(bowPoses.supply); bowObj.rotation.set(0, bowSnap.ry, 0); if (dirty) spawnBag();
  } else if (s.tray.bow === 'present' && dirty && !s.order_id && s.mode !== 'order' && bag.userData.s > 0) spawnBag();                  // reset with the bow never used
  // bow state machine
  if (s.bow_step === 'skipped') { /* later orders: no bow */ }
  else if (bowMode === 'supply' && valve === 'vacuum' && (s.step === 'bow pick' || s.step === 'bow push')) bowMode = 'carried';             // suction on at the bow point
  else if (bowMode === 'carried' && (s.step === 'bow release' || s.step === 'lid push' || s.step === 'conveyor' || /back to the bow pre-place/i.test(label))) stickBow();   // pressed onto the bag: it stays there
  else if (bowMode === 'supply' && s.tray.bow === 'used' && valve !== 'vacuum') stickBow();      // connected late: already on the bag
  if (bowMode === 'carried') { bowObj.position.copy(tcp).add(new THREE.Vector3(0, -bowObj.userData.h / 2, 0)); bowObj.rotation.set(0, bowSnap.ry, 0); }
  // close: the bracket head pushes the arm-side panel top in (contact, not a timer): every bracket vertex inside its swing (in front of the fold
  // line, above it, within the fold length) sets the panel angle to at least that vertex's angle from vertical; the magnets do the rest
  if (s.step === 'lid push' && s.joints) {                                                                                  // reported joints (the drawn arm is smoothed and may lag)
    const j0 = lidJ || s.joints; let p = 0;
    for (let k = 1; k <= 6; k++) p = Math.max(p, bracketFlapPush(j0.map((v, i) => v + (s.joints[i] - v) * k / 6)));      // sub-steps: the head may move ~15 mm per frame
    applyJoints(shownJoints); lidJ = s.joints.slice();
    if (p > bag.userData.flapP) setFlap(bag, p >= (bagCfg.snap_at || 0.7) ? 1 : p);   // magnets: past snap_at both tops pull together         // the head runs a few mm over the top: past 81 deg it lies flat
  } else if (bag.userData.flapP < 1 && (s.step === 'conveyor' || (s.step === 'idle' && bag.userData.flapP > 0))) setFlap(bag, 1);      // the lid push always comes before the conveyor (covers missed push frames)
  if (s.step !== 'lid push') lidJ = null;
  animBag(bag, dt);
  // conveyor run: while DO2 is ON the bag (with the bow) slides toward the tower end and stays at the far end
  if (s.do && s.do.conveyor && dt > 0) placeBagAt(bag, Math.min(bagCfg.run_m != null ? bagCfg.run_m : (bagCfg.belt_length_mm || 300) / 1000, bag.userData.s + (bagCfg.belt_speed_mm_s || 60) / 1000 * dt));
}
const _bv = new THREE.Vector3();
let lidJ = null, bracketMesh = null;
function bracketFlapPush(j) {                                                                              // closure 0..1 of the arm-side panel top, the bracket posed at joints j
  if (!bracketMesh && links.tool) links.tool.traverse(o => { if (o.isMesh && o.name === 'tool_black') bracketMesh = o; });
  const mesh = bracketMesh; if (!mesh || !bag) return 0;
  applyJoints(j); mesh.updateWorldMatrix(true, false); bag.updateWorldMatrix(true, false);
  const { W, D, F, yf, meet } = bagDims(), P = mesh.geometry.attributes.position;
  let best = 0;
  for (let i = 0; i < P.count; i++) {
    _bv.fromBufferAttribute(P, i); mesh.localToWorld(_bv); bag.worldToLocal(_bv);
    const u = _bv.x + W / 2, h = _bv.y - yf;                                                               // from the arm-side fold line: across the bag, up
    if (u <= 0 || h <= 0 || Math.abs(_bv.z) > D / 2 + 0.01 || Math.hypot(u, h) > F) continue;              // inside the swing of the panel top
    best = Math.max(best, Math.atan2(u, h) / meet);
  }
  return Math.min(1, best);
}
function updateTrayVisuals(tray, now = performance.now()) {
  if (!tray) return;
  for (const [n, node] of Object.entries(slotNodes)) {
    const st = tray.slots[n] || 'present';
    node.visible = st === 'present' || st === 'failed' || (st === 'picking' && Math.floor(now / 350) % 2 === 0);
    node.material.color.set(st === 'failed' ? STATE_COLOR.failed : node.userData.base);          // store colour; failed = red
    node.material.emissive.set(st === 'failed' ? 0x7a1612 : st === 'picking' ? 0x6a4a0a : node.userData.base);
    node.material.emissiveIntensity = st === 'failed' ? 1 : st === 'picking' ? 0.9 : 0.18;
  }
}

// ---------------------------------------------------------------- panel
const logEl = $('log'); let lastEvent = null, prevState = null;
function log(text, cls = '') {
  const li = document.createElement('li'); li.className = cls;
  li.innerHTML = `<time>${new Date().toLocaleTimeString()}</time>`; li.append(document.createTextNode(text)); logEl.prepend(li);
  while (logEl.children.length > 60) logEl.lastChild.remove();
}
function flag(text, cls) { const s = document.createElement('span'); s.className = cls; s.textContent = text; return s; }
const fmt = (v, d = 1) => (v === null || v === undefined || Number.isNaN(v)) ? '-' : Number(v).toFixed(d);
let trayOrder = null;
// Gem names/colours come from mg400_model.json gem.catalog, copied from the Unity storefront (ShowcaseCabinet Slot_0..8 = P1..P9).
function gemInfo(n) {
  const g = kin && kin.m.gem || {}, c = (g.catalog || {})[n], s = (g.slots || {})[n] || ['round', '#2fbf9a'];
  return { name: c ? c.name : `Gem P${n}`, shape: c ? c.shape : s[0], color: c ? c.color : s[1], price: c ? c.price : null };
}
// Gem picture for the tray cards: a top view of the cut (round brilliant or emerald step cut) drawn as SVG in the store colour.
// The Unity project has no gem icon images, so the picture is drawn here from the shape and the colour.
function shade(hex, f) {                                             // f > 0 toward white, f < 0 toward black
  const v = parseInt(hex.slice(1), 16), ch = [v >> 16, (v >> 8) & 255, v & 255].map(c => Math.round(f >= 0 ? c + (255 - c) * f : c * (1 + f)));
  return '#' + ch.map(c => c.toString(16).padStart(2, '0')).join('');
}
function gemSvg(shape, col, uid) {
  const P = pts => pts.map(p => p.map(v => v.toFixed(2)).join(',')).join(' ');
  const poly = (pts, f, extra = '') => `<polygon points="${P(pts)}" fill="${shade(col, f)}" ${extra}/>`;
  const edge = 'stroke="rgba(255,255,255,.35)" stroke-width=".4" stroke-linejoin="round"';
  let body = '';
  if (shape === 'emerald') {                                          // step cut: outer octagon, two step rings, table
    const oct = (w, h, c) => [[-w + c, -h], [w - c, -h], [w, -h + c], [w, h - c], [w - c, h], [-w + c, h], [-w, h - c], [-w, -h + c]].map(([x, y]) => [20 + x, 20 + y]);
    const rings = [oct(13, 17.5, 4.5), oct(10, 14.2, 3.4), oct(7, 11, 2.4)];
    const sideF = [0.35, 0.1, -0.05, -0.3, -0.45, -0.25, 0.0, 0.2];          // light from the top left
    for (let r = 0; r < 2; r++) for (let i = 0; i < 8; i++) { const a = rings[r], b = rings[r + 1], j = (i + 1) % 8;
      body += poly([a[i], a[j], b[j], b[i]], sideF[i] * (r ? 0.7 : 1) - r * 0.05, edge); }
    body += poly(rings[2], 0.18, edge);
    body += `<polygon points="${P([rings[2][0], rings[2][1], [26, 13], [15, 22]])}" fill="#fff" opacity=".22"/>`;
  } else {                                                             // round brilliant: girdle circle, 8 bezel kites, 8 stars, octagon table
    const R = 17, T = 8.2, c = 20, at = (r, k) => [c + r * Math.cos(k * Math.PI / 8 - Math.PI / 2), c + r * Math.sin(k * Math.PI / 8 - Math.PI / 2)];
    body += `<circle cx="20" cy="20" r="${R}" fill="${shade(col, -0.25)}"/>`;
    for (let i = 0; i < 16; i++) {                                     // upper-girdle facets around the rim
      const f = Math.cos((i / 16) * 2 * Math.PI + 0.8) * 0.35 - 0.05;
      body += poly([at(R, i), at(R, i + 1), at(R * 0.72, i + (i % 2 ? 0 : 1))], f, edge);
    }
    for (let i = 0; i < 8; i++) {                                      // bezel kites and star facets
      const k = 2 * i, f = Math.cos((i / 8) * 2 * Math.PI + 0.8) * 0.4;
      body += poly([at(T, k - 1), at(R * 0.72, k - 1), at(R, k), at(R * 0.72, k + 1), at(T, k + 1)].slice(0, 5), f * 0.8, edge);
      body += poly([at(T, k + 1), at(R * 0.72, k + 1), at(T, k + 3)], f * 0.5 + 0.1, edge);
    }
    body += poly(Array.from({ length: 8 }, (_, i) => at(T, 2 * i + 1)), 0.22, edge);
    body += `<polygon points="${P([at(T, 15), at(T, 1), at(T, 3), [c - 2, c + 1]])}" fill="#fff" opacity=".25"/>`;
  }
  return `<svg class="gem-pic" viewBox="0 0 40 40" aria-hidden="true"><defs><radialGradient id="gl${uid}" cx=".5" cy=".55" r=".5"><stop offset="0" stop-color="${col}" stop-opacity=".55"/><stop offset="1" stop-color="${col}" stop-opacity="0"/></radialGradient></defs>`
    + `<circle cx="20" cy="21" r="20" fill="url(#gl${uid})"/>${body}<path d="M27 8l1 2.4 2.4 1-2.4 1-1 2.4-1-2.4-2.4-1 2.4-1z" fill="#fff" opacity=".9"/></svg>`;
}
const gemLabel = n => `P${n} ${gemInfo(n).name}`;
const STEP_NICE = s => String(s || '-').replace(/\bP([1-9])\b/, (m, n) => `P${n} ${gemInfo(+n).name}`);
function layoutTrayGrid(slots) {                                      // 3x3 from the taught slot positions (rows by x, columns by y)
  const ids = Object.keys(slots).map(Number).sort((a, b) => a - b), grid = $('tray-grid'); grid.innerHTML = '';
  const byX = ids.map(n => [n, slots[n][0], slots[n][1]]).sort((a, b) => b[1] - a[1]);
  const rows = []; for (let i = 0; i < byX.length; i += 3) rows.push(byX.slice(i, i + 3).sort((a, b) => a[2] - b[2]));
  trayOrder = rows.flat().map(r => r[0]);
  for (const n of trayOrder) {
    const gi = gemInfo(n), c = document.createElement('div'); c.className = 'cell s-present'; c.id = `cell-${n}`;
    c.title = gi.price != null ? `${gi.name}: ${gi.price.toLocaleString()} THB` : gi.name;
    c.style.setProperty('--c', gi.color);
    c.innerHTML = `<span class="slot">P${n}</span>${gemSvg(gi.shape, gi.color, n)}<div class="name"></div><div class="st">present</div>`;
    c.querySelector('.name').textContent = gi.name; grid.append(c);
  }
}
function renderPanel(s) {
  $('robot-mode').textContent = `${s.robot_mode_name || '-'}${s.robot_mode != null ? ' (' + s.robot_mode + ')' : ''}`;
  $('alarm').textContent = s.alarm_ids && s.alarm_ids.length ? s.alarm_ids.join(', ') : 'none';
  const rm = $('run-mode'); rm.textContent = s.mode || '-'; rm.className = 'pill' + (s.mode === 'order' ? ' order' : s.mode && s.mode !== 'idle' ? ' maint' : '');
  $('order').textContent = s.order_id || 'No active order';
  $('step').textContent = STEP_NICE(s.step);
  $('step-count').textContent = s.step_total ? `step ${s.step_index} of ${s.step_total}` : '';
  $('step-bar').style.width = s.step_total ? `${Math.max(0, Math.min(100, 100 * s.step_index / s.step_total))}%` : '0%';
  $('step-label').textContent = s.step_label || '';
  $('queue').textContent = s.queue ? `${s.queue} waiting` : 'empty';
  const flags = $('flags'); flags.innerHTML = '';
  if (s.estopped) flags.append(flag('E-STOP', 'f-bad'));
  if (s.queue_paused) flags.append(flag(`queue paused: ${s.queue_paused}`, 'f-warn'));
  if (s.alarm_ids && s.alarm_ids.length) flags.append(flag(`alarm ${s.alarm_ids.join(',')}`, 'f-bad'));
  if (s.server_mode && s.server_mode !== 'real') flags.append(flag(String(s.server_mode).toUpperCase(), 'f-warn'));
  const jr = $('joints').children, tr = $('tcp').children;
  for (let i = 0; i < 4; i++) { jr[i].textContent = fmt(shownJoints[i]); tr[i].textContent = s.tcp ? fmt(s.tcp[i]) : '-'; }
  $('joint-src').textContent = jointsFromIk ? 'joints: computed from the TCP (twin inverse kinematics)' : 'joints: read from the robot';
  const d = s.do || {};
  $('do-conveyor').textContent = d.conveyor ? 'ON' : 'off'; $('do-valve').textContent = d.valve || '-';
  $('led-conveyor').className = 'led' + (d.conveyor ? ' on' : '');
  $('led-valve').className = 'led' + (d.valve === 'vacuum' || d.valve === 'suck' || d.valve === 'on' ? ' vac' : d.valve === 'release' || d.valve === 'blow' ? ' rel' : '');
  const t = s.tray; if (t) {
    $('gems-left').textContent = `${t.gems_left} / 9 left`; $('bow').textContent = t.bow;
    for (const [n, st] of Object.entries(t.slots)) { const c = $(`cell-${n}`); if (c) { c.className = `cell s-${st}`; c.lastChild.textContent = st; } }
  }
  $('bow-step').textContent = s.bow_step === 'skipped' ? 'skipped (already used)' : s.bow_step === 'attach' ? 'attaching' : '-';
}
function diffEvents(s) {
  const p = prevState; prevState = s;
  if (s.last_event && s.last_event !== lastEvent) { lastEvent = s.last_event; log(s.last_event); }
  if (!p) return;
  if (s.tray && p.tray) {
    for (const [n, st] of Object.entries(s.tray.slots)) if (p.tray.slots[n] !== st) log(`${gemLabel(n)}: ${p.tray.slots[n]} -> ${st}`, st === 'failed' ? 'bad' : '');
    if (s.tray.bow !== p.tray.bow) log(`bow: ${p.tray.bow} -> ${s.tray.bow}`);
  }
  if (JSON.stringify(s.alarm_ids) !== JSON.stringify(p.alarm_ids) && s.alarm_ids && s.alarm_ids.length) log(`ALARM ${s.alarm_ids.join(',')}`, 'bad');
  if (s.estopped !== p.estopped) log(s.estopped ? 'E-STOP active' : 'E-STOP cleared');
  if (s.queue_paused !== p.queue_paused) log(s.queue_paused ? `queue paused: ${s.queue_paused}` : 'queue resumed');
  if (s.bow_step !== p.bow_step && s.bow_step === 'skipped') log('Bow already used: skipping the bow step');
}

// ---------------------------------------------------------------- state input
let hello = null, lastFrameAt = 0, online = false, lastState = null;
function onHello(h) {
  hello = h; layoutTrayGrid(h.slots || {}); buildMarkers(h);
  $('legend').innerHTML = '<b>Gems</b><span><i style="background:#2fbf9a"></i>present (store colour)</span><span><i style="background:#fbbf24"></i>picking (blinks)</span><span><i style="background:#8b95a4"></i>picked (hidden)</span><span><i style="background:#f87171"></i>failed</span><span><i style="background:#60a5fa;border-radius:2px;height:3px"></i>TCP trail, last 10 s</span>';
  log(`connected to the ${h.mode || '?'} robot server ${h.version || ''}${h.sim_kinematics ? ' (kinematics: ' + h.sim_kinematics + ')' : ''}`);
}
function onState(s) {
  if (window.__twin && window.__twin.paused) return;                 // debug: freeze on the last state
  lastState = s; lastFrameAt = performance.now();
  if (s.joints) { jointsFromIk = false; for (let i = 0; i < 4; i++) targetJoints[i] = s.joints[i]; }
  else if (s.tcp && kin) { const j = kin.inverse(s.tcp); if (j) { jointsFromIk = true; for (let i = 0; i < 4; i++) targetJoints[i] = j[i]; } }
  if (!hello) return;
  updateTrayVisuals(s.tray); updateBow(s); diffEvents(s); renderPanel(s); renderKpis(s);
}
function setOnline(on, text, sub) {
  online = on; document.body.classList.toggle('offline', !on); $('offline-banner').hidden = on;
  $('dot').className = 'dot ' + (on ? 'on' : 'off'); $('conn-text').textContent = text; $('conn').title = sub || '';
}
let ws = null, retry = 0;
function connect() {
  if (DEMO) return startDemo();
  setOnline(false, 'connecting...', WS_URL);
  try { ws = new WebSocket(WS_URL); } catch (e) { return later(); }
  ws.onopen = () => { retry = 0; setOnline(true, 'connected', WS_URL); };
  ws.onmessage = ev => { let m; try { m = JSON.parse(ev.data); } catch { return; } if (m.type === 'hello') onHello(m); else if (m.type === 'state') onState(m); };
  ws.onclose = () => { if (online) log('connection lost', 'bad'); setOnline(false, 'OFFLINE - reconnecting', WS_URL); later(); };
  ws.onerror = () => { try { ws.close(); } catch { /* ignore */ } };
}
function later() { retry = Math.min(retry + 1, 5); setTimeout(connect, 1000 * retry); }

// ---------------------------------------------------------------- offline demo (?demo=1): scripted motion, no robot server
async function startDemo() {
  hello = null; const h = await (await fetch('/api/demo_hello')).json(); setOnline(true, 'DEMO (scripted, no robot)', 'not connected to any robot'); onHello(h);
  const pts = ['rest', 'bow_ready', 'bow_pick', 'bow_preplace', 'bow_place', 'push_ready', 'push_end', 'drop'].map(n => h.points[n].joints);
  const t0 = performance.now(); const tray = { slots: Object.fromEntries(Object.keys(h.slots).map(n => [n, 'present'])), bow: 'present', gems_left: 9 };
  setInterval(() => {
    const t = (performance.now() - t0) / 1000 / 2.5, i = Math.floor(t) % pts.length, f = t - Math.floor(t), a = pts[i], b = pts[(i + 1) % pts.length];
    const j = a.map((v, k) => v + (b[k] - v) * (f < .5 ? 2 * f * f : 1 - 2 * (1 - f) * (1 - f)));
    const cyc = Math.floor(t / pts.length); tray.slots['5'] = i >= 3 || cyc % 2 ? (i === 2 ? 'picking' : 'picked') : 'present'; if (i === 0 && f < .1) tray.slots['5'] = 'present';
    tray.bow = i >= 5 ? 'used' : 'present'; tray.gems_left = Object.values(tray.slots).filter(s => s === 'present').length;
    onState({ type: 'state', robot_mode: 5, robot_mode_name: 'enabled', alarm_ids: [], joints: j, tcp: kin ? kin.forward(j) : null, do: { conveyor: i === 6, valve: i === 2 ? 'vacuum' : 'off' },
      mode: 'order', order_id: 'DEMO-1', step: ['picking P5', 'bow pick', 'bow pick', 'bow push', 'bow push', 'lid push', 'lid push', 'conveyor'][i], step_index: i + 1, step_total: 8, queue: 0, queue_paused: null, estopped: false, server_mode: 'demo', tray: JSON.parse(JSON.stringify(tray)), bow_step: 'attach', last_event: `demo step ${i + 1}` });
  }, 66);
}

// ---------------------------------------------------------------- training station (approximate scenery from the Dobot CAD)
const stationGroup = new THREE.Group(); scene.add(stationGroup);
const station = { belt: null, beltTex: null, lamps: {}, cover: null };
async function loadStation() {
  const root = await loadGlb('station'); stationGroup.add(root);
  root.traverse(o => {
    if (!o.isMesh) return;
    o.castShadow = o.receiveShadow = true;
    if (o.name === 'belt') {
      const c = document.createElement('canvas'); c.width = 64; c.height = 64; const g = c.getContext('2d');
      g.fillStyle = '#17181b'; g.fillRect(0, 0, 64, 64); g.fillStyle = '#3d4046'; g.fillRect(0, 0, 64, 7); g.fillStyle = '#26282c'; g.fillRect(0, 32, 64, 3);
      const tex = new THREE.CanvasTexture(c); tex.wrapS = tex.wrapT = THREE.RepeatWrapping; tex.colorSpace = THREE.SRGBColorSpace; tex.anisotropy = 4;
      o.material = new THREE.MeshStandardMaterial({ map: tex, roughness: 0.9, metalness: 0 }); station.belt = o; station.beltTex = tex;
    } else if (o.name.startsWith('lamp_')) {
      o.material = o.material.clone(); o.material.emissive = new THREE.Color(0x000000); station.lamps[o.name.slice(5)] = o;
    } else if (o.name === 'glass') {                                    // clear cover, feed barrel, camera lens glass: see through, drawn after the opaque parts
      Object.assign(o.material, { transparent: true, opacity: 0.25, depthWrite: false }); o.renderOrder = 5; o.castShadow = false; station.glass = o;
    }
  });
  const box = $('show-station'); box.checked = localStorage.getItem('showStation') !== '0';
  const apply = () => { stationGroup.visible = box.checked; if (armBase) armBase.visible = !box.checked; table.visible = grid.visible = !box.checked; localStorage.setItem('showStation', box.checked ? '1' : '0'); };
  box.onchange = apply; apply();
  edgesRoot = [robotRoot, stationGroup]; applyEdges(); placeHolo();
}
// ---- CAD edge lines (like the SolidWorks render): built on first use, one LineSegments per opaque mesh
let edgesRoot = null, edgesBuilt = false;
function applyEdges() {
  const on = $('show-edges').checked; localStorage.setItem('showEdges', on ? '1' : '0');
  if (on && !edgesBuilt && edgesRoot) {
    edgesBuilt = true; const mat = new THREE.LineBasicMaterial({ color: 0x1d2128, transparent: true, opacity: 0.55 });
    for (const rootObj of edgesRoot) { const meshes = []; rootObj.traverse(o => { if (o.isMesh && !o.userData.edge && !(o.material && o.material.transparent)) meshes.push(o); });
      for (const m of meshes) { const e = new THREE.LineSegments(new THREE.EdgesGeometry(m.geometry, 32), mat); e.userData.edge = true; m.add(e); } }
  }
  for (const rootObj of edgesRoot || []) rootObj.traverse(o => { if (o.userData.edge) o.visible = on; });
}
window.__twin = { station, camera, controls, get bow() { return bowObj; }, get bag() { return bag; }, get gems() { return [!!gemCarry, gemFall.length, bag && bag.userData.n]; }, get mode() { return bowMode; }, get state() { return lastState; }, get poses() { return bowPoses; }, tcp: () => userToGl(kin.forward(shownJoints)), shown: shownJoints };   // read-only debug handle
const LAMP_COLOR = { green: 0x22ff66, yellow: 0xffd21f, red: 0xff2a2a };
function updateStation(state, dt, isOnline) {
  if (!station.belt) return;
  if (isOnline && state && state.do && state.do.conveyor) station.beltTex.offset.x = (station.beltTex.offset.x - dt * ((kin.m.bag && kin.m.bag.belt_speed_mm_s) || 60) / 1000 / 0.04 + 1) % 1;      // belt runs while DO2 is ON
  let lit = null;
  if (isOnline && state) lit = (state.estopped || (state.alarm_ids && state.alarm_ids.length) || state.step === 'failed') ? 'red' : state.mode === 'order' ? 'yellow' : 'green';
  for (const [name, mesh] of Object.entries(station.lamps)) { const on = name === lit; mesh.material.emissive.setHex(on ? LAMP_COLOR[name] : 0x000000); mesh.material.emissiveIntensity = on ? 1.6 : 0; }
}

// ---------------------------------------------------------------- fixed-size labels (HTML, overlap-resolved) + slot hover
const _v = new THREE.Vector3();
function updateLabels() {
  const w = canvas.clientWidth, h = canvas.clientHeight, items = [];
  for (const L of labelDefs) {
    _v.copy(L.pos).project(camera);
    const vis = _v.z < 1 && _v.z > -1; L.el.style.display = vis ? '' : 'none'; if (!vis) continue;
    L.x = (_v.x * 0.5 + 0.5) * w; L.y = (-_v.y * 0.5 + 0.5) * h; L.w = L.el.offsetWidth || 70; L.h = L.el.offsetHeight || 22; items.push(L);
  }
  const placed = [];
  items.sort((a, b) => b.y - a.y);                                        // lowest anchors first; later ones move up until they are free
  for (const L of items) {
    let lift = 12;
    const rect = () => ({ x0: L.x - L.w / 2 - 3, x1: L.x + L.w / 2 + 3, y0: L.y - lift - L.h - 3, y1: L.y - lift + 3 });
    for (let guard = 0; guard < 30; guard++) {
      const r = rect(); const hit = placed.find(p => r.x0 < p.x1 && r.x1 > p.x0 && r.y0 < p.y1 && r.y1 > p.y0);
      if (!hit) break; lift += (r.y1 - hit.y0) + 2 > 4 ? (r.y1 - hit.y0) + 2 : 6;
    }
    placed.push(rect()); L.lift = lift;
    L.el.style.transform = `translate(${L.x}px, ${L.y - lift}px) translate(-50%, -100%)`; L.el.style.setProperty('--leader', `${lift}px`);
  }
}
const ray = new THREE.Raycaster(), mouse = new THREE.Vector2(), tip = $('tip');
canvas.addEventListener('pointermove', ev => {
  const r = canvas.getBoundingClientRect(); mouse.set(((ev.clientX - r.left) / r.width) * 2 - 1, -((ev.clientY - r.top) / r.height) * 2 + 1);
  ray.setFromCamera(mouse, camera); const hit = ray.intersectObjects(hitMeshes, false)[0];
  if (hit && lastState && lastState.tray) { const n = hit.object.userData.slot; tip.hidden = false; const gi = gemInfo(n);
    tip.innerHTML = `<b><span class="sw" style="background:${gi.color}"></span></b><div class="row"><span>slot</span><span>P${n} (${gi.shape})</span></div><div class="row"><span>state</span><span></span></div>` + (gi.price != null ? `<div class="row"><span>price</span><span>${gi.price.toLocaleString()} THB</span></div>` : '');
    tip.querySelector('b').append(gi.name); tip.querySelectorAll('.row')[1].lastChild.textContent = lastState.tray.slots[n] || 'present'; tip.style.left = (ev.clientX - r.left) + 'px'; tip.style.top = (ev.clientY - r.top) + 'px'; }
  else tip.hidden = true;
});
canvas.addEventListener('pointerleave', () => { tip.hidden = true; });

// ---------------------------------------------------------------- render loop
let prevT = performance.now();
function frame(now) {
  requestAnimationFrame(frame); const dt = Math.min(0.1, (now - prevT) / 1000); prevT = now;
  if (kin) {
    if (online && lastFrameAt && now - lastFrameAt > OFFLINE_AFTER_MS && !DEMO) setOnline(false, 'OFFLINE - no data', `no frame for ${((now - lastFrameAt) / 1000).toFixed(0)} s`);
    else if (!online && ws && ws.readyState === 1 && now - lastFrameAt < OFFLINE_AFTER_MS) setOnline(true, 'connected', WS_URL);
    if (online) {                                                  // offline: freeze everything where it was
      const k = 1 - Math.exp(-dt / SMOOTH_TAU); for (let i = 0; i < 4; i++) shownJoints[i] += (targetJoints[i] - shownJoints[i]) * k;
      applyJoints(shownJoints); pushTrail(now); updateTrail(now); sampleSpeed(now); tickHolo(now);
      if (lastState) { updateTrayVisuals(lastState.tray, now); updateBow(lastState); const jr = $('joints').children, tr = $('tcp').children; const f = kin.forward(shownJoints); for (let i = 0; i < 4; i++) { jr[i].textContent = fmt(shownJoints[i]); tr[i].textContent = fmt(lastState.tcp ? lastState.tcp[i] : f[i]); } }
    }
  }
  updateStation(lastState, dt, online); controls.update(); updateLabels(); renderScene();
}
function bindToggle(id, key, dflt, apply) { const el = $(id); el.checked = (localStorage.getItem(key) ?? (dflt ? '1' : '0')) === '1'; el.onchange = () => { localStorage.setItem(key, el.checked ? '1' : '0'); apply(el.checked); }; apply(el.checked); }
const syncLabels = () => { $('labels').style.display = ($('show-labels').checked && $('show-markers').checked) ? '' : 'none'; };
bindToggle('show-markers', 'showMarkers', true, on => { world.visible = on; syncLabels(); });
bindToggle('show-labels', 'showLabels', true, syncLabels);
// ---- theme (dark control-room default / light): page colours from CSS variables, scene colours here
const holo = new THREE.Group(); holo.visible = false; scene.add(holo);
function glowTexture() {                                              // soft radial glow under the station
  const c = document.createElement('canvas'); c.width = c.height = 256; const g = c.getContext('2d'), r = g.createRadialGradient(128, 128, 0, 128, 128, 128);
  r.addColorStop(0, 'rgba(255,255,255,.55)'); r.addColorStop(0.45, 'rgba(255,255,255,.18)'); r.addColorStop(1, 'rgba(255,255,255,0)'); g.fillStyle = r; g.fillRect(0, 0, 256, 256);
  const t = new THREE.CanvasTexture(c); t.colorSpace = THREE.SRGBColorSpace; return t;
}
let holoGrid = null;
function setGrid(c1, c2, opacity) {                                   // GridHelper colours are vertex colours: rebuild it per theme
  if (holoGrid) { holo.remove(holoGrid); holoGrid.geometry.dispose(); holoGrid.material.dispose(); }
  holoGrid = new THREE.GridHelper(6, 120, c1, c2); Object.assign(holoGrid.material, { transparent: true, opacity, depthWrite: false }); holo.add(holoGrid);
}
const holoGlow = new THREE.Mesh(new THREE.PlaneGeometry(2.6, 2.6), new THREE.MeshBasicMaterial({ map: glowTexture(), color: 0x2a8cff, transparent: true, depthWrite: false, blending: THREE.AdditiveBlending }));
holoGlow.rotation.x = -Math.PI / 2; holoGlow.position.y = 0.002; holo.add(holoGlow); holo.position.set(0.12, -0.02, -0.12);
// Shrine theme extras: a dark water floor with slow ripple rings, and a blood-red moon fixed behind the scene (a child of the camera)
function fadeTexture() {                                              // alpha map: solid in the middle, fading out at the rim
  const c = document.createElement('canvas'); c.width = c.height = 256; const g = c.getContext('2d'), r = g.createRadialGradient(128, 128, 40, 128, 128, 128);
  r.addColorStop(0, '#fff'); r.addColorStop(0.55, '#ddd'); r.addColorStop(1, '#000'); g.fillStyle = r; g.fillRect(0, 0, 256, 256); return new THREE.CanvasTexture(c);
}
const water = new THREE.Mesh(new THREE.CircleGeometry(2.6, 64), new THREE.MeshStandardMaterial({ color: 0x0b1026, roughness: 0.3, metalness: 0.55, transparent: true, alphaMap: fadeTexture(), depthWrite: false }));
water.rotation.x = -Math.PI / 2; water.receiveShadow = true; water.visible = false; holo.add(water);
const ripples = []; for (let i = 0; i < 6; i++) { const m = new THREE.Mesh(new THREE.RingGeometry(0.995, 1, 96), new THREE.MeshBasicMaterial({ color: 0x5a6aa8, transparent: true, opacity: 0, depthWrite: false }));
  m.rotation.x = -Math.PI / 2; m.position.y = 0.003; m.userData.phase = i / 6; m.visible = false; holo.add(m); ripples.push(m); }
function moonTexture() {
  const c = document.createElement('canvas'); c.width = c.height = 512; const g = c.getContext('2d');
  const halo = g.createRadialGradient(256, 256, 120, 256, 256, 256); halo.addColorStop(0, 'rgba(190,20,28,.55)'); halo.addColorStop(1, 'rgba(120,0,10,0)'); g.fillStyle = halo; g.fillRect(0, 0, 512, 512);
  const disc = g.createRadialGradient(230, 220, 10, 256, 256, 150); disc.addColorStop(0, '#d8343a'); disc.addColorStop(0.7, '#9e1018'); disc.addColorStop(1, '#6e0a10');
  g.fillStyle = disc; g.beginPath(); g.arc(256, 256, 148, 0, Math.PI * 2); g.fill();
  for (let i = 0; i < 260; i++) { g.fillStyle = `rgba(40,0,4,${Math.random() * 0.18})`; g.beginPath(); g.arc(256 + (Math.random() - 0.5) * 260, 256 + (Math.random() - 0.5) * 260, Math.random() * 14, 0, Math.PI * 2); g.fill(); }
  g.globalCompositeOperation = 'destination-in'; const clip = g.createRadialGradient(256, 256, 0, 256, 256, 256); clip.addColorStop(0, '#000'); clip.addColorStop(0.98, '#000'); clip.addColorStop(1, 'rgba(0,0,0,0)'); g.fillStyle = clip; g.fillRect(0, 0, 512, 512);
  const t = new THREE.CanvasTexture(c); t.colorSpace = THREE.SRGBColorSpace; return t;
}
// The moon hangs behind the station, fixed in the upper middle of the view (a child of the camera). The station hides it (depth test),
// the water floor does not write depth so the moon shows over it, drawn after the floor (renderOrder).
const moon = new THREE.Sprite(new THREE.SpriteMaterial({ map: moonTexture(), fog: false, depthWrite: false, transparent: true }));
moon.scale.set(5.2, 5.2, 1); moon.position.set(0.15, 1.15, -7); moon.renderOrder = 3; moon.visible = false; camera.add(moon); scene.add(camera);
water.renderOrder = 1; holoGlow.renderOrder = 2; ripples.forEach(m => { m.renderOrder = 2; });
function renderScene() { renderer.render(scene, camera); }
function tickHolo(t) {                                                // ripples spread out from the station and fade
  if (!water.visible) return;
  for (const m of ripples) { const p = (t / 9000 + m.userData.phase) % 1, r = 0.55 + p * 1.8; m.scale.set(r, r, 1); m.material.opacity = 0.35 * Math.sin(Math.PI * p); }
}
const THEMES = {
  dark:   { bg: 0x050c18, fog: [0x050c18, 3.2, 7.5], hemi: [0xffffff, 0x8e97a6, 0.95], sun: [0xffffff, 2.2], fill: [0x7fb8ff, 1.0], grid: [0x1d6fb8, 0x0d2c4d, 0.55], glow: [0x2a8cff, 1, true] },
  light:  { bg: 0xe9eef5, fog: null, hemi: [0xffffff, 0x8e97a6, 1.15], sun: [0xffffff, 2.2], fill: [0xdbe6ff, 0.7], grid: [0x9db4d4, 0xc9d6e8, 0.6], glow: [0x8fb8ea, 0.5, false] },
  shrine: { bg: 0x0a0305, fog: [0x0a0305, 2.8, 6.5], hemi: [0xd8c4cc, 0x14060c, 0.45], sun: [0xff4a3a, 1.6], fill: [0x4a5cff, 0.75], grid: null, glow: [0xc8141e, 0.7, true], water: true, moon: true },
};
let theme = 'dark', lightTheme = false;
function applyTheme(name) {
  if (!THEMES[name]) name = 'dark'; const T = THEMES[name]; theme = name; lightTheme = name === 'light';
  document.body.classList.toggle('lightbg', name === 'light'); document.body.classList.toggle('shrine', name === 'shrine');
  document.querySelectorAll('#theme-seg button').forEach(b => b.classList.toggle('on', b.dataset.theme === name));
  scene.background = new THREE.Color(T.bg); scene.fog = T.fog ? new THREE.Fog(...T.fog) : null;
  hemi.color.set(T.hemi[0]); hemi.groundColor.set(T.hemi[1]); hemi.intensity = T.hemi[2];
  sun.color.set(T.sun[0]); sun.intensity = T.sun[1]; fill.color.set(T.fill[0]); fill.intensity = T.fill[1];
  if (T.grid) setGrid(...T.grid); else if (holoGrid) { holo.remove(holoGrid); holoGrid = null; }
  holoGlow.material.color.set(T.glow[0]); holoGlow.material.opacity = T.glow[1]; holoGlow.material.blending = T.glow[2] ? THREE.AdditiveBlending : THREE.NormalBlending; holoGlow.material.needsUpdate = true;
  water.visible = !!T.water; ripples.forEach(m => { m.visible = !!T.water; }); moon.visible = !!T.moon;
  localStorage.setItem('twinTheme', name); drawSpark();
}
function placeHolo() {                                                // put the floor grid at the foot of the station model
  const b = new THREE.Box3().setFromObject(stationGroup); if (!b.isEmpty()) holo.position.y = b.min.y - 0.001; holo.visible = true;
}

// ---- header clock, KPIs and the TCP speed sparkline
function tickClock() {
  const d = new Date(); $('clock-date').textContent = d.toLocaleDateString(undefined, { weekday: 'short', year: 'numeric', month: 'short', day: 'numeric' });
  $('clock-time').textContent = d.toLocaleTimeString(undefined, { hour12: false });
}
tickClock(); setInterval(tickClock, 1000);
function renderKpis(s) {
  const t = s.tray; if (t) {
    $('kpi-gems').textContent = `${t.gems_left} / 9`;
    let v = 0; for (const [n, st] of Object.entries(t.slots)) if (st === 'present') v += gemInfo(n).price || 0; $('kpi-value').textContent = v.toLocaleString();
  }
  $('kpi-step').textContent = s.step_total ? `${Math.round(100 * s.step_index / s.step_total)} %` : 'idle';
}
const speedHist = []; let lastSpeedAt = 0, lastSpeedTcp = null;
function sampleSpeed(now) {                                          // mm/s of the drawn TCP, 10 samples a second, last 10 s
  if (now - lastSpeedAt < 100 || !kin) return; const p = kin.forward(shownJoints);
  if (lastSpeedTcp) { const dt = (now - lastSpeedAt) / 1000, v = Math.hypot(p[0] - lastSpeedTcp[0], p[1] - lastSpeedTcp[1], p[2] - lastSpeedTcp[2]) / dt; speedHist.push(v); if (speedHist.length > 100) speedHist.shift(); $('kpi-speed').textContent = Math.round(v); }
  lastSpeedTcp = p; lastSpeedAt = now; drawSpark();
}
function drawSpark() {
  const c = $('spark'); if (!c) return; const w = c.clientWidth, h = c.clientHeight; if (!w) return;
  const dpr = Math.min(devicePixelRatio, 2); if (c.width !== Math.round(w * dpr)) { c.width = Math.round(w * dpr); c.height = Math.round(h * dpr); }
  const g = c.getContext('2d'); g.setTransform(dpr, 0, 0, dpr, 0, 0); g.clearRect(0, 0, w, h);
  const css = getComputedStyle(document.body), acc = css.getPropertyValue('--acc').trim() || '#3fb8ff', line = css.getPropertyValue('--line').trim(), muted = css.getPropertyValue('--muted').trim();
  const top = Math.max(100, ...speedHist) * 1.1;
  g.strokeStyle = line; g.lineWidth = 1; for (let i = 1; i < 4; i++) { const y = Math.round(h * i / 4) + 0.5; g.beginPath(); g.moveTo(0, y); g.lineTo(w, y); g.stroke(); }
  g.fillStyle = muted; g.font = '10px Segoe UI, sans-serif'; g.fillText(`${Math.round(top)} mm/s`, 4, 11);
  if (speedHist.length < 2) return;
  const X = i => w * i / 99, Y = v => h - 2 - (h - 14) * v / top, off = 100 - speedHist.length;
  g.beginPath(); speedHist.forEach((v, i) => i ? g.lineTo(X(i + off), Y(v)) : g.moveTo(X(i + off), Y(v)));
  g.strokeStyle = acc; g.lineWidth = 1.8; g.shadowColor = acc; g.shadowBlur = lightTheme ? 0 : 8; g.stroke(); g.shadowBlur = 0;
  g.lineTo(X(99), h); g.lineTo(X(off), h); g.closePath(); const grad = g.createLinearGradient(0, 0, 0, h); grad.addColorStop(0, acc + '55'); grad.addColorStop(1, acc + '00'); g.fillStyle = grad; g.fill();
}
document.querySelectorAll('#theme-seg button').forEach(b => b.onclick = () => applyTheme(b.dataset.theme));
applyTheme(localStorage.getItem('twinTheme') || (localStorage.getItem('twinTheme.light') === '1' ? 'light' : 'dark'));   // the dashboard opens dark the first time
addEventListener('resize', drawSpark);
$('show-edges').onchange = applyEdges; $('show-edges').checked = localStorage.getItem('showEdges') === '1';
buildRobot().then(() => { requestAnimationFrame(frame); connect(); return loadStation(); }).catch(e => { $('conn-text').textContent = 'failed to load the model: ' + e; console.error(e); });
