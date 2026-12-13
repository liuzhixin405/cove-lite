// 场景：天空(Preetham)、光照、雾、地面、砖墙、木箱掩体；AABB 碰撞体 + 子弹命中网格
'use strict';
class World {
  constructor(scene) {
    this.scene = scene;
    this.colliders = [];   // {minX,maxX,minZ,maxZ}
    this.hitMeshes = [];   // 子弹可击中的网格
    this._texCache = {};
  }

  // 程序化画布贴图（加载失败/file:// 被拦时的保底，加载成功后自动替换）
  _fallbackTex(color, speckle) {
    const c = document.createElement('canvas'); c.width = c.height = 128;
    const g = c.getContext('2d');
    g.fillStyle = color; g.fillRect(0, 0, 128, 128);
    for (let i = 0; i < 900; i++) {
      g.fillStyle = 'rgba(' + speckle + ',' + (0.04 + Math.random() * 0.1) + ')';
      g.fillRect(Math.random() * 128, Math.random() * 128, 2, 2);
    }
    const t = new THREE.CanvasTexture(c);
    t.wrapS = t.wrapT = THREE.RepeatWrapping;
    return t;
  }

  // 异步加载 PBR 贴图；先给保底画布贴图，成功后原位替换
  _tex(key, url, rx, ry, fallbackColor, fallbackSpeckle) {
    if (this._texCache[key]) return this._texCache[key];
    const t = this._fallbackTex(fallbackColor, fallbackSpeckle);
    t.repeat.set(rx, ry);
    this._texCache[key] = t;
    new THREE.TextureLoader().load(url, (tex) => {
      tex.wrapS = tex.wrapT = THREE.RepeatWrapping;
      tex.repeat.set(rx, ry);
      tex.encoding = THREE.sRGBEncoding;
      const old = this._texCache[key];
      this._texCache[key] = tex;
      // 通知使用方材质更新（材质在 material.map === old 时替换）
      const mats = tex.__mats || [];
      mats.forEach((m) => { m.map = tex; m.needsUpdate = true; });
      tex.__old = old;
    }, undefined, () => {});
    return t;
  }

  // 带贴图替换跟踪的材质工厂
  _mat(params, texKey) {
    const m = new THREE.MeshStandardMaterial(params);
    if (texKey && this._texCache[texKey]) {
      const t = this._texCache[texKey];
      m.map = t;
      (t.__mats = t.__mats || []).push(m);
    }
    return m;
  }

  _box(w, h, d, x, y, z, mat, shadow = true) {
    const mesh = new THREE.Mesh(new THREE.BoxGeometry(w, h, d), mat);
    mesh.position.set(x, y, z);
    mesh.castShadow = shadow; mesh.receiveShadow = true;
    this.scene.add(mesh);
    this.hitMeshes.push(mesh);
    this.colliders.push({ minX: x - w / 2, maxX: x + w / 2, minZ: z - d / 2, maxZ: z + d / 2 });
    return mesh;
  }

  build() {
    const S = CFG.arena.size, H = CFG.arena.wallH, half = S / 2;

    // 天空 + 太阳
    const sky = new THREE.Sky();
    sky.scale.setScalar(10000);
    this.scene.add(sky);
    const u = sky.material.uniforms;
    u.turbidity.value = 6; u.rayleigh.value = 1.4;
    u.mieCoefficient.value = 0.005; u.mieDirectionalG.value = 0.8;
    const phi = THREE.MathUtils.degToRad(90 - CFG.sun.elevation);
    const theta = THREE.MathUtils.degToRad(CFG.sun.azimuth);
    const sunPos = new THREE.Vector3().setFromSphericalCoords(1, phi, theta);
    u.sunPosition.value.copy(sunPos);
    this.sunDir = sunPos.clone();

    this.scene.fog = new THREE.Fog(CFG.fog.color, CFG.fog.near, CFG.fog.far);
    this.scene.background = new THREE.Color(CFG.fog.color);

    const hemi = new THREE.HemisphereLight(0xcfd8e6, 0x5b5347, 0.55);
    this.scene.add(hemi);
    const sun = new THREE.DirectionalLight(0xfff2e0, 1.6);
    sun.position.copy(sunPos).multiplyScalar(60);
    sun.castShadow = true;
    sun.shadow.mapSize.set(2048, 2048);
    const sc = sun.shadow.camera;
    sc.left = -45; sc.right = 45; sc.top = 45; sc.bottom = -45; sc.far = 200;
    sun.shadow.bias = -0.0004;
    this.scene.add(sun);

    // 地面：混凝土地坪
    const floorTex = this._tex('floor', 'assets/textures/polyhaven/concrete_floor_02_diff_1k.jpg', 18, 18, '#8a8d90', '60,60,64');
    const floorMat = this._mat({ color: 0x9a9da0, roughness: 0.95, metalness: 0.02 }, 'floor');
    const floor = new THREE.Mesh(new THREE.PlaneGeometry(S + 2, S + 2), floorMat);
    floor.rotation.x = -Math.PI / 2;
    floor.receiveShadow = true;
    this.scene.add(floor);
    this.hitMeshes.push(floor);

    // 四周砖墙
    const brick = this._mat({ color: 0xb0876a, roughness: 0.9, metalness: 0.02 }, 'brick');
    const bt = this._texCache.brick;
    const wallT = 1;
    this._box(S + wallT * 2, H, wallT, 0, H / 2, -half - wallT / 2, brick);
    this._box(S + wallT * 2, H, wallT, 0, H / 2, half + wallT / 2, brick);
    this._box(wallT, H, S, -half - wallT / 2, H / 2, 0, brick);
    this._box(wallT, H, S, half + wallT / 2, H / 2, 0, brick);
    // 墙顶压沿（视觉）
    const capMat = this._mat({ color: 0x6e5847, roughness: 0.85 });
    this._box(S + 3, 0.3, 2, 0, H + 0.15, -half - 0.5, capMat, false);
    this._box(S + 3, 0.3, 2, 0, H + 0.15, half + 0.5, capMat, false);

    // 掩体：木箱与混凝土墩（确定性布局，避开中央出生点）
    const crate = this._mat({ color: 0x8f6b42, roughness: 0.8 }, 'crate');
    this._tex('crate', 'assets/textures/hardwood2_diffuse.jpg', 1, 1, '#8f6b42', '70,50,30');
    crate.map = this._texCache.crate; (this._texCache.crate.__mats ||= []).push(crate); crate.needsUpdate = true;
    const conc = this._mat({ color: 0x9aa0a3, roughness: 0.95 }, 'conc');
    const covers = [
      [ 8, 1.6, 1.6, -10, 0, -8], [-12, 2.2, 2.2, 12, 0, 10], [ 6, 1.2, 6, 14, 0, -14],
      [-7, 1.6, 1.6, 6, 0, 16],  [ 16, 1.8, 1.8, -18, 0, 6], [-18, 1.4, 4, -6, 0, -18],
      [ 3, 2.6, 1.2, -2, 0, 8],  [ 20, 1.5, 1.5, 4, 0, 20],  [-20, 2.0, 2.0, 18, 0, -6],
      [ 10, 1.0, 3, -16, 0, 16], [-4, 1.8, 1.8, 22, 0, 2],   [ 0, 1.3, 5, -24, 0, -2],
    ];
    covers.forEach(([w, h, d, x, , z], i) => this._box(w, h, d, x, h / 2, z, i % 2 ? conc : crate));
    // 两根立柱
    this._box(1.2, H, 1.2, -24, H / 2, 24, conc);
    this._box(1.2, H, 1.2, 24, H / 2, -24, conc);
  }

  // 敌人生成点（围墙内一圈）
  spawnPoints() {
    const r = CFG.arena.size / 2 - 3;
    const pts = [];
    for (let i = 0; i < 8; i++) {
      const a = (i / 8) * Math.PI * 2 + 0.4;
      pts.push(new THREE.Vector3(Math.cos(a) * r, 0, Math.sin(a) * r));
    }
    return pts;
  }

  // 圆形(XZ) vs AABB 碰撞推挤；返回修正后的位置
  collide(pos, radius) {
    for (const c of this.colliders) {
      const nx = Math.max(c.minX, Math.min(pos.x, c.maxX));
      const nz = Math.max(c.minZ, Math.min(pos.z, c.maxZ));
      const dx = pos.x - nx, dz = pos.z - nz;
      const d2 = dx * dx + dz * dz;
      if (d2 < radius * radius && d2 > 1e-9) {
        const d = Math.sqrt(d2);
        pos.x = nx + (dx / d) * radius;
        pos.z = nz + (dz / d) * radius;
      } else if (d2 <= 1e-9) {
        pos.x += radius; // 极端情况：圆心在盒内，直接推出
      }
    }
    const lim = CFG.arena.size / 2 - radius - 0.5;
    pos.x = Math.max(-lim, Math.min(lim, pos.x));
    pos.z = Math.max(-lim, Math.min(lim, pos.z));
    return pos;
  }
}