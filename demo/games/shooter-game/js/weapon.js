// 武器：三把枪（步枪/霰弹/手枪）、程序化低模视图模型（独立场景渲染防穿墙）、
//  hitscan 射击、弹道tracer、枪口火光、后坐力、换弹、扩散
'use strict';
class WeaponMgr {
  constructor(camera, scene, world, player, enemies) {
    this.camera = camera; this.scene = scene; this.world = world;
    this.player = player; this.enemies = enemies;
    this.current = 'rifle';
    this.state = {};                       // 每把枪 {mag, reserve}
    for (const k in CFG.weapons) this.state[k] = { mag: CFG.weapons[k].mag, reserve: CFG.weapons[k].reserve };
    this.cooldown = 0; this.reloading = false; this.reloadT = 0;
    this.spreadShots = 0; this.sinceShot = 9;
    this.recoilPitch = 0; this.recoilYaw = 0;
    this.mouseDown = false; this.mouseEdge = false;
    this.switchT = 0;                      // 切枪动画计时
    this.tracers = []; this.sparks = [];
    this.flash = new THREE.PointLight(0xffc46a, 0, 9, 2);
    scene.add(this.flash);
    this._buildViewmodel();
    this._bindInput();
  }
  get def() { return CFG.weapons[this.current]; }
  get st() { return this.state[this.current]; }

  // ---- 输入 ----
  _bindInput() {
    document.addEventListener('mousedown', (e) => {
      if (e.button === 0 && document.pointerLockElement) { this.mouseDown = true; this.mouseEdge = true; }
    });
    addEventListener('mouseup', (e) => { if (e.button === 0) this.mouseDown = false; });
    addEventListener('keydown', (e) => {
      if (e.code === 'KeyR') this.startReload();
      if (e.code === 'Digit1') this.switchTo('rifle');
      if (e.code === 'Digit2') this.switchTo('shotgun');
      if (e.code === 'Digit3') this.switchTo('pistol');
      if (e.code === 'KeyQ') this.switchTo(this.current === 'rifle' ? 'pistol' : 'rifle');
    });
  }
  switchTo(key) {
    if (key === this.current || this.switchT > 0 || !CFG.weapons[key]) return;
    this.current = key; this.reloading = false; this.cooldown = 0.25; this.switchT = 0.25;
    this._showGun();
  }
  startReload() {
    const d = this.def, s = this.st;
    if (this.reloading || s.mag >= d.mag || s.reserve <= 0) return;
    this.reloading = true; this.reloadT = d.reload;
    AUDIO.reloadStart();
  }

  // ---- 视图模型（独立场景）----
  _buildViewmodel() {
    this.vScene = new THREE.Scene();
    this.vCam = new THREE.PerspectiveCamera(60, 1, 0.01, 10);
    this.vScene.add(new THREE.AmbientLight(0xffffff, 0.7));
    const dl = new THREE.DirectionalLight(0xfff0dd, 1.2); dl.position.set(0.5, 1, 1);
    this.vScene.add(dl);
    const metal = new THREE.MeshStandardMaterial({ color: 0x2b2e33, roughness: 0.45, metalness: 0.75 });
    const wood = new THREE.MeshStandardMaterial({ color: 0x6f4a28, roughness: 0.65, metalness: 0.05 });
    const dark = new THREE.MeshStandardMaterial({ color: 0x1a1c1f, roughness: 0.6, metalness: 0.4 });
    const B = (w, h, d, x, y, z, m, rx = 0) => {
      const b = new THREE.Mesh(new THREE.BoxGeometry(w, h, d), m);
      b.position.set(x, y, z); b.rotation.x = rx; return b;
    };
    // 步枪
    const rifle = new THREE.Group();
    rifle.add(B(0.06, 0.09, 0.44, 0, 0, 0, metal), B(0.028, 0.028, 0.34, 0, 0.012, -0.38, dark),
      B(0.05, 0.085, 0.2, 0, -0.015, 0.3, wood), B(0.05, 0.16, 0.08, 0, -0.11, -0.04, dark, 0.25),
      B(0.042, 0.1, 0.05, 0, -0.075, 0.14, wood, 0.3), B(0.02, 0.05, 0.02, 0, 0.06, -0.5, dark),
      B(0.05, 0.02, 0.3, 0, 0.055, -0.1, wood));
    // 霰弹枪
    const shotgun = new THREE.Group();
    shotgun.add(B(0.06, 0.085, 0.5, 0, 0, 0, metal), B(0.036, 0.036, 0.5, 0, 0.03, -0.42, dark),
      B(0.055, 0.055, 0.14, 0, -0.02, -0.3, wood), B(0.05, 0.09, 0.22, 0, -0.02, 0.32, wood),
      B(0.042, 0.09, 0.05, 0, -0.07, 0.16, wood, 0.35));
    // 手枪
    const pistol = new THREE.Group();
    pistol.add(B(0.05, 0.07, 0.24, 0, 0.02, -0.08, metal), B(0.046, 0.11, 0.06, 0, -0.06, 0.03, dark, 0.22),
      B(0.03, 0.03, 0.06, 0, 0.045, -0.18, dark));
    this.guns = { rifle, shotgun, pistol };
    for (const k in this.guns) { this.guns[k].visible = false; this.vScene.add(this.guns[k]); }
    this.vmBase = new THREE.Vector3(0.16, -0.17, -0.32);
    this.vmKick = 0;
    this._showGun();
  }
  _showGun() { for (const k in this.guns) this.guns[k].visible = (k === this.current); }
  onResize(aspect) { this.vCam.aspect = aspect; this.vCam.updateProjectionMatrix(); }

  // ---- 射击 ----
  currentSpread() {
    const d = this.def;
    return d.spread + d.spreadGrow * Math.min(this.spreadShots, 12);
  }
  _fireOnce() {
    const d = this.def, s = this.st;
    if (s.mag <= 0) { AUDIO.empty(); this.cooldown = 0.25; return; }
    s.mag--;
    this.cooldown = d.rof;
    this.sinceShot = 0; this.spreadShots++;
    AUDIO.shot(this._soundKey(), { gain: this.current === 'pistol' ? 0.8 : 1 });
    // 后坐力与视图模型上跳
    this.recoilPitch += d.recoil;
    this.recoilYaw += (Math.random() - 0.5) * d.recoil * 0.8;
    this.vmKick = 1;
    this._muzzleFlash();
    // 命中判定
    const rc = new THREE.Raycaster();
    const pellets = d.pellets || 1;
    for (let i = 0; i < pellets; i++) {
      const sp = this.currentSpread();
      const dir = new THREE.Vector3((Math.random() - 0.5) * sp * 2, (Math.random() - 0.5) * sp * 2, -1)
        .normalize().applyQuaternion(this.camera.quaternion);
      rc.set(this.camera.position, dir);
      rc.far = 120;
      const targets = this.world.hitMeshes.concat(this.enemies.hitMeshes);
      const hits = rc.intersectObjects(targets, false);
      const h = hits[0];
      const end = h ? h.point : rc.ray.at(120, new THREE.Vector3());
      if (h && h.object.userData.isEnemy) {
        const part = h.object.userData.part;
        this.enemies.damage(h.object.userData.enemy, d.dmg * (part === 'head' ? 2.2 : 1), part);
        if (this.onHit) this.onHit(part);
      } else if (h) {
        this._spark(h.point);
      }
      this._tracer(end);
    }
  }
  _soundKey() { return this.def.sound === 'cz' ? 'pistol' : this.def.sound === 'shotty' ? 'shotgun' : 'rifle'; }
  _muzzleWorld() {
    return this.camera.localToWorld(new THREE.Vector3(0.14, -0.12, -0.7));
  }
  _muzzleFlash() {
    const m = this._muzzleWorld();
    this.flash.position.copy(m);
    this.flash.intensity = 6;
  }
  _tracer(end) {
    const g = new THREE.BufferGeometry().setFromPoints([this._muzzleWorld(), end]);
    const m = new THREE.LineBasicMaterial({ color: 0xffd27a, transparent: true, opacity: 0.85 });
    const line = new THREE.Line(g, m);
    this.scene.add(line);
    this.tracers.push({ obj: line, ttl: 0.06 });
  }
  _spark(p) {
    const mesh = new THREE.Mesh(new THREE.SphereGeometry(0.05, 6, 6),
      new THREE.MeshBasicMaterial({ color: 0xffe9b0, transparent: true, opacity: 0.9 }));
    mesh.position.copy(p);
    this.scene.add(mesh);
    this.sparks.push({ obj: mesh, ttl: 0.09 });
  }

  update(dt) {
    this.cooldown -= dt; this.sinceShot += dt; this.switchT -= dt;
    if (this.sinceShot > 0.35) this.spreadShots = 0;
    // 开火
    const wantFire = this.def.auto ? this.mouseDown : this.mouseEdge;
    if (!this.reloading && this.switchT <= 0 && this.cooldown <= 0 && wantFire && this.player.alive) {
      this._fireOnce();
    }
    this.mouseEdge = false;
    // 换弹
    if (this.reloading) {
      this.reloadT -= dt;
      if (this.reloadT <= 0) {
        const d = this.def, s = this.st;
        const need = d.mag - s.mag, take = Math.min(need, s.reserve);
        s.mag += take; s.reserve -= take;
        this.reloading = false;
        AUDIO.reloadEnd();
      }
    }
    // 后坐力衰减（由 main 施加到相机）
    const decay = Math.exp(-dt * 11);
    this.recoilPitch *= decay; this.recoilYaw *= decay;
    // 视图模型动画：呼吸摆动 + 开火上跳 + 切枪下沉
    this.vmKick *= Math.exp(-dt * 14);
    const g = this.guns[this.current];
    const t = this.player.now;
    const bobX = Math.sin(this.player.bobPhase) * 0.006;
    const bobY = Math.abs(Math.cos(this.player.bobPhase)) * 0.005;
    const dip = this.switchT > 0 ? -0.25 * (this.switchT / 0.25) : 0;
    g.position.set(this.vmBase.x + bobX, this.vmBase.y + bobY + dip - this.vmKick * 0.01, this.vmBase.z + this.vmKick * 0.06);
    g.rotation.x = this.vmKick * 0.12 + (this.reloading ? -0.5 * Math.sin((1 - this.reloadT / this.def.reload) * Math.PI) : 0);
    // 火光与特效寿命
    this.flash.intensity *= Math.exp(-dt * 30);
    if (this.flash.intensity < 0.05) this.flash.intensity = 0;
    for (const arr of [this.tracers, this.sparks]) {
      for (let i = arr.length - 1; i >= 0; i--) {
        arr[i].ttl -= dt;
        if (arr[i].ttl <= 0) {
          this.scene.remove(arr[i].obj);
          arr[i].obj.geometry?.dispose(); arr[i].obj.material.dispose();
          arr.splice(i, 1);
        }
      }
    }
  }
  render(renderer) {
    renderer.autoClear = false;
    renderer.clearDepth();
    renderer.render(this.vScene, this.vCam);
    renderer.autoClear = true;
  }
  hudInfo() {
    const s = this.st;
    return { name: this.def.name, mag: s.mag, magSize: this.def.mag, reserve: s.reserve,
      reloading: this.reloading, spread: this.currentSpread(), auto: this.def.auto };
  }
}