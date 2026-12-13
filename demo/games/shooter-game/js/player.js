// 玩家：指针锁定视角、WASD 移动、跳跃、碰撞、血量与回复
'use strict';
class Player {
  constructor(camera, world) {
    this.camera = camera;
    this.world = world;
    this.pos = new THREE.Vector3(0, 0, 0);   // 脚底位置（y=0 地面）
    this.velY = 0;
    this.grounded = true;
    this.yaw = Math.PI; this.pitch = 0;
    this.keys = {};
    this.hp = CFG.player.hp;
    this.alive = true;
    this.lastHurt = -99;
    this.now = 0;
    this.bobPhase = 0;
    this._bind();
  }
  _bind() {
    addEventListener('keydown', (e) => { this.keys[e.code] = true; if (e.code === 'Space') e.preventDefault(); });
    addEventListener('keyup', (e) => { this.keys[e.code] = false; });
    addEventListener('mousemove', (e) => {
      if (!document.pointerLockElement) return;
      const s = 0.0022;
      this.yaw -= e.movementX * s;
      this.pitch -= e.movementY * s;
      const lim = Math.PI / 2 - 0.05;
      this.pitch = Math.max(-lim, Math.min(lim, this.pitch));
    });
  }
  update(dt) {
    this.now += dt;
    const k = this.keys, p = CFG.player;
    // 相对朝向的移动输入
    let fx = 0, fz = 0;
    if (k.KeyW) fz -= 1;
    if (k.KeyS) fz += 1;
    if (k.KeyA) fx -= 1;
    if (k.KeyD) fx += 1;
    const speed = (k.ShiftLeft || k.ShiftRight) ? p.sprint : p.walk;
    const sin = Math.sin(this.yaw), cos = Math.cos(this.yaw);
    let dx = 0, dz = 0;
    if (fx || fz) {
      const len = Math.hypot(fx, fz);
      fx /= len; fz /= len;
      // yaw 旋转：前向 = (-sin, -cos)，右向 = (cos, -sin)
      dx = (fx * cos + fz * sin) * speed * dt;
      dz = (-fx * sin + fz * cos) * speed * dt;
      this.bobPhase += dt * speed * 1.6;
    }
    this.pos.x += dx; this.pos.z += dz;
    // 跳跃与重力
    if (k.Space && this.grounded) { this.velY = p.jump; this.grounded = false; }
    this.velY -= p.gravity * dt;
    this.pos.y += this.velY * dt;
    if (this.pos.y <= 0) { this.pos.y = 0; this.velY = 0; this.grounded = true; }
    // 碰撞
    this.world.collide(this.pos, p.radius);
    // 回血
    if (this.now - this.lastHurt > p.regenDelay && this.hp < p.hp && this.alive) {
      this.hp = Math.min(p.hp, this.hp + p.regenRate * dt);
    }
    // 相机：位置 + 视角 + 走路摆动
    const bob = (this.grounded && (dx || dz)) ? Math.sin(this.bobPhase) * 0.035 : 0;
    this.camera.position.set(this.pos.x, this.pos.y + p.eyeH + bob, this.pos.z);
    this.camera.rotation.set(this.pitch, this.yaw, 0);
  }
  damage(n) {
    if (!this.alive) return;
    this.hp -= n;
    this.lastHurt = this.now;
    AUDIO.hurt();
    if (this.hp <= 0) { this.hp = 0; this.alive = false; }
  }
  // 敌我距离（XZ）
  distTo(v) { return Math.hypot(v.x - this.pos.x, v.z - this.pos.z); }
}