// MG400 kinematics for the page: the same math as twin_kinematics.py, plus the link poses used to draw the arm.
// Planar frame (rho, z) in mm inside the J1 yaw frame. Angles in degrees. "R(a)" turns a vector clockwise (rho right, z up).
const rad = d => d * Math.PI / 180;
const R = (a, v) => [v[0] * Math.cos(a) + v[1] * Math.sin(a), -v[0] * Math.sin(a) + v[1] * Math.cos(a)];
const add = (a, b) => [a[0] + b[0], a[1] + b[1]];

export class MG400 {
  constructor(model) {
    const me = model.user_frame_1_measured;               // DobotStudio values override the fitted frame (x, y, z = frame origin in the base frame)
    this.m = me && ['x', 'y', 'z'].every(k => typeof me[k] === 'number') ? { ...model, base_x: -me.x, base_y: -me.y, user_frame_z: me.z } : model;
    model = this.m;
    this.rho0 = model.p2[0] + model.tool.rho;
    this.z0 = model.p2[1] - model.tool.below_wrist;
  }
  // User frame 1 -> robot base frame (mm)
  userToBase(x, y, z) { return [x - this.m.base_x, y - this.m.base_y, z + this.m.user_frame_z]; }
  forward(j) {                                          // joints -> User-frame (x, y, z, r), mm / deg
    const m = this.m, a = rad(j[1]), b = rad(j[2]), th = rad(j[0]);
    const rho = this.rho0 + m.L1 * Math.sin(a) + m.L2 * Math.cos(b);
    const z = this.z0 + m.L1 * Math.cos(a) - m.L2 * Math.sin(b);
    return [m.base_x + rho * Math.cos(th), m.base_y + rho * Math.sin(th), z, j[0] + j[3]];
  }
  inverse(p) {                                          // User-frame (x, y, z, r) -> joints, or null
    const m = this.m, dx = p[0] - m.base_x, dy = p[1] - m.base_y;
    const rho = Math.hypot(dx, dy), j1 = Math.atan2(dy, dx) * 180 / Math.PI;
    const A = rho - this.rho0, B = p[2] - this.z0;
    const s = (A * A + B * B - m.L1 * m.L1 - m.L2 * m.L2) / (2 * m.L1 * m.L2);
    if (Math.abs(s) > 1) return null;
    const g = Math.asin(s), P = m.L1 + m.L2 * Math.sin(g), Q = m.L2 * Math.cos(g), den = P * P + Q * Q;
    const alpha = Math.atan2((A * P - B * Q) / den, (A * Q + B * P) / den);
    return [j1, alpha * 180 / Math.PI, (alpha - g) * 180 / Math.PI, p[3] - j1];
  }
  // Pose of every link in the planar frame: {pivot0 (zero pose), pivot (now), angle (rad, clockwise)}; mm.
  links(j) {
    const m = this.m, P2 = m.p2, a = rad(j[1]), f = rad(j[2]), c = m.cad;
    const E0 = [P2[0], P2[1] + m.L1], W0 = [E0[0] + m.L2, E0[1]];
    const E = add(P2, R(a, [0, m.L1])), W = add(E, R(f, [m.L2, 0]));
    const Q = q => add(P2, R(f, q)), Q0 = q => add(P2, q);
    return {
      rear_arm:    { pivot0: P2, pivot: P2, angle: a },
      crank:       { pivot0: P2, pivot: P2, angle: f },
      bar_front:   { pivot0: Q0(c.bar_front_q), pivot: Q(c.bar_front_q), angle: a },
      bar_rear:    { pivot0: Q0(c.bar_rear_q), pivot: Q(c.bar_rear_q), angle: a },
      elbow_plates:{ pivot0: E0, pivot: E, angle: 0 },
      forearm:     { pivot0: E0, pivot: E, angle: f },
      top_bar:     { pivot0: add(E0, c.top_bar_a), pivot: add(E, c.top_bar_a), angle: f },
      wrist:       { pivot0: W0, pivot: W, angle: 0 },
      tool:        { pivot: add(W, [m.tool.rho, 0]) },         // J4 axis at wrist height
    };
  }
}
