// 场景：天空(Preetham)、光照、雾、地面、砖墙、掩体；AABB 碰撞体 + 子弹命中网格。
// 支持多场景预设（SCENE_PRESETS），主菜单里可切换并整体重建。
'use strict';

// ---- 多场景预设 ----
// 每个预设定义：天空/雾/光照参数、地面与墙体颜色贴图、掩体材质色、掩体布局。
// covers 条目：[宽, 高, 深, x, z, 材质类型]，y 自动取 高/2；布局均避开中央出生点。
const SCENE_PRESETS = {
  yard: {
    name: '白天靶场',
    desc: '正午阳光下的混凝土靶场，砖墙与木箱掩体，视野开阔，适合练枪。',
    sky: { turbidity: 6, rayleigh: 1.4, mieCoefficient: 0.005, mieDirectionalG: 0.8, elevation: 24, azimuth: 140 },
    fog: { color: 0xbcc8d6, near: 30, far: 110 },
    hemi: { skyColor: 0xcfd8e6, groundColor: 0x5b5347, intensity: 0.55 },
    sun: { color: 0xfff2e0, intensity: 1.6 },
    floor: { color: 0x9a9da0, roughness: 0.95, metalness: 0.02,
      texUrl: 'assets/textures/polyhaven/concrete_floor_02_diff_1k.jpg', fbColor: '#8a8d90', fbSpeckle: '60,60,64' },
    wall: { color: 0xb0876a, roughness: 0.9, metalness: 0.02,
      texUrl: 'assets/textures/polyhaven/brick_wall_02_diff_1k.jpg', fbColor: '#b0876a', fbSpeckle: '120,90,70' },
    crate: { color: 0x8f6b42, roughness: 0.8, texUrl: 'assets/textures/hardwood2_diffuse.jpg', fbColor: '#8f6b42', fbSpeckle: '70,50,30' },
    conc: { color: 0x9aa0a3, roughness: 0.95 },
    covers: [
      [8, 1.6, 1.6, -10, -8, 'crate'], [-12, 2.2, 2.2, 12, 10, 'conc'], [6, 1.2, 6, 14, -14, 'crate'],
      [-7, 1.6, 1.6, 6, 16, 'conc'], [16, 1.8, 1.8, -18, 6, 'crate'], [-18, 1.4, 4, -6, -18, 'conc'],
      [3, 2.6, 1.2, -2, 8, 'crate'], [20, 1.5, 1.5, 4, 20, 'conc'], [-20, 2.0, 2.0, 18, -6, 'crate'],
      [10, 1.0, 3, -16, 16, 'conc'], [-4, 1.8, 1.8, 22, 2, 'crate'], [0, 1.3, 5, -24, -2, 'conc'],
    ],
    pillars: [[-24, 24], [24, -24]],
  },
  night: {
    name: '深夜突袭',
    desc: '月光下的夜袭战场，雾气浓、视野短，敌枪口火光更醒目，考验听声辨位。',
    sky: { turbidity: 10, rayleigh: 0.4, mieCoefficient: 0.004, mieDirectionalG: 0.7, elevation: 6, azimuth: 200 },
    fog: { color: 0x11161f, near: 18, far: 70 },
    hemi: { skyColor: 0x2c3a55, groundColor: 0x11141a, intensity: 0.35 },
    sun: { color: 0xa8c4ff, intensity: 0.5 },   // 冷色月光
    floor: { color: 0x3c4046, roughness: 0.95, metalness: 0.02,
      texUrl: 'assets/textures/polyhaven/concrete_floor_02_diff_1k.jpg', fbColor: '#33373d', fbSpeckle: '20,22,26' },
    wall: { color: 0x57493f, roughness: 0.92, metalness: 0.02,
      texUrl: 'assets/textures/polyhaven/brick_wall_02_diff_1k.jpg', fbColor: '#57493f', fbSpeckle: '80,65,55' },
    crate: { color: 0x6f5436, roughness: 0.85, texUrl: 'assets/textures/hardwood2_diffuse.jpg', fbColor: '#6f5436', fbSpeckle: '50,38,24' },
    conc: { color: 0x6a7076, roughness: 0.95 },
    covers: [
      [6, 2.4, 1.2, -8, -6, 'conc'], [6, 2.4, 1.2, 8, 6, 'conc'],
      [-10, 1.6, 1.6, 10, -10, 'crate'], [12, 2.2, 2.2, -14, 8, 'crate'],
      [4, 1.2, 8, -4, 14, 'conc'], [4, 1.2, 8, 4, -14, 'conc'],
      [-16, 1.8, 1.8, 16, -16, 'crate'], [18, 1.5, 1.5, -18, -2, 'conc'],
      [-6, 2.0, 2.0, 6, 18, 'crate'], [14, 1.6, 4, -12, 16, 'conc'],
      [-20, 1.4, 1.4, 18, 10, 'crate'], [0, 2.6, 1.2, -16, -18, 'conc'],
    ],
    pillars: [[-24, -24], [24, 24], [-24, 24], [24, -24]],
  },
  desert: {
    name: '荒漠前线',
    desc: '沙尘漫天的荒漠前线，岩石与沙袋掩体错落，日照强烈、射速更快。',
    sky: { turbidity: 12, rayleigh: 2.2, mieCoefficient: 0.02, mieDirectionalG: 0.85, elevation: 55, azimuth: 160 },
    fog: { color: 0xd9c69c, near: 35, far: 130 },
    hemi: { skyColor: 0xe8d9b0, groundColor: 0x8a7248, intensity: 0.6 },
    sun: { color: 0xffedc8, intensity: 1.9 },
    floor: { color: 0xcdb37e, roughness: 1.0, metalness: 0, texUrl: '', fbColor: '#cdb37e', fbSpeckle: '150,125,85' },
    wall: { color: 0xb99c6b, roughness: 0.95, metalness: 0.02, texUrl: '', fbColor: '#b99c6b', fbSpeckle: '140,115,80' },
    crate: { color: 0xa8895a, roughness: 0.9, texUrl: '', fbColor: '#a8895a', fbSpeckle: '90,72,48' },
    conc: { color: 0xb5a184, roughness: 0.95 },
    rock: { color: 0x9a7d55, roughness: 0.98 },
    covers: [
      [5, 2.0, 5, -10, -8, 'rock'], [3, 1.2, 3, 9, 7, 'rock'], [6, 2.6, 2, -14, 10, 'crate'],
      [2.4, 1.0, 2.4, 6, -12, 'rock'], [4, 1.6, 4, 16, -6, 'rock'], [-8, 1.8, 1.8, -6, 14, 'crate'],
      [3, 1.0, 6, 12, 12, 'rock'], [-16, 2.2, 2.2, 14, -14, 'rock'], [-12, 1.4, 1.4, -18, -14, 'crate'],
      [5, 1.8, 1.8, 2, -18, 'conc'], [-4, 1.2, 3, 8, 18, 'rock'], [18, 1.6, 1.6, -20, 8, 'conc'],
    ],
    pillars: [[-24, 24], [24, -24]],
  },
};

class World {
  constructor(scene) {
    this.scene = scene;
    this.colliders = [];   // {minX,maxX,minZ,maxZ}
    this.hitMeshes = [];   // 子弹可击中的网格
    this._texCache = {};
    this.sceneId = 'yard';   // 当前场景预设 id
    this._built = [];        // build() 创建的全部对象，切换场景时整体移除
  }

  // 记录并加入场景（切换场景时按 _built 整体回收）
  _add(obj) { this.scene.add(obj); this._built.push(obj); return obj; }

  // 清空当前场景的所有对象。
  // 注意：colliders / hitMeshes 必须保持数组同一性（player/enemies/weapon 持有引用），
  // 只清空内容、不重新赋值。
  _clear() {
    for (const o of this._built) {
      this.scene.remove(o);
      o.traverse((c) => {
        if (c.geometry) c.geometry.dispose();
        if (c.material) (Array.isArray(c.material) ? c.material : [c.material]).forEach((m) => m.dispose());
      });
    }
    this._built.length = 0;
    this.colliders.length = 0;
    this.hitMeshes.length = 0;
  }

  // 切换场景并重建（应在没有敌人生成时调用，如主菜单）
  setScene(id) {
    if (!SCENE_PRESETS[id] || id === this.sceneId) return;
    this.sceneId = id;
    this._clear();
    this.build();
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

  // 异步加载 PBR 贴图；先给保底画布贴图，成功后原位替换。url 为空则只用程序化贴图。
  _tex(key, url, rx, ry, fallbackColor, fallbackSpeckle) {
    if (this._texCache[key]) return this._texCache[key];
    const t = this._fallbackTex(fallbackColor, fallbackSpeckle);
    t.repeat.set(rx, ry);
    this._texCache[key] = t;
    if (!url) return t;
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
    this._add(mesh);
    this.hitMeshes.push(mesh);
    this.colliders.push({ minX: x - w / 2, maxX: x + w / 2, minZ: z - d / 2, maxZ: z + d / 2 });
    return mesh;
  }

  build() {
    const P = SCENE_PRESETS[this.sceneId] || SCENE_PRESETS.yard;
    const S = CFG.arena.size, H = CFG.arena.wallH, half = S / 2;
    const texKey = (name) => `${name}:${this.sceneId}`;   // 贴图缓存按场景隔离，避免串场

    // 天空 + 太阳（参数来自场景预设）
    const sky = new THREE.Sky();
    sky.scale.setScalar(10000);
    this._add(sky);
    const u = sky.material.uniforms;
    u.turbidity.value = P.sky.turbidity; u.rayleigh.value = P.sky.rayleigh;
    u.mieCoefficient.value = P.sky.mieCoefficient; u.mieDirectionalG.value = P.sky.mieDirectionalG;
    const phi = THREE.MathUtils.degToRad(90 - P.sky.elevation);
    const theta = THREE.MathUtils.degToRad(P.sky.azimuth);
    const sunPos = new THREE.Vector3().setFromSphericalCoords(1, phi, theta);
    u.sunPosition.value.copy(sunPos);
    this.sunDir = sunPos.clone();

    this.scene.fog = new THREE.Fog(P.fog.color, P.fog.near, P.fog.far);
    this.scene.background = new THREE.Color(P.fog.color);

    const hemi = new THREE.HemisphereLight(P.hemi.skyColor, P.hemi.groundColor, P.hemi.intensity);
    this._add(hemi);
    const sun = new THREE.DirectionalLight(P.sun.color, P.sun.intensity);
    sun.position.copy(sunPos).multiplyScalar(60);
    sun.castShadow = true;
    sun.shadow.mapSize.set(2048, 2048);
    const sc = sun.shadow.camera;
    sc.left = -45; sc.right = 45; sc.top = 45; sc.bottom = -45; sc.far = 200;
    sun.shadow.bias = -0.0004;
    this._add(sun);

    // 地面：按预设颜色/贴图
    const floorTex = this._tex(texKey('floor'), P.floor.texUrl, 18, 18, P.floor.fbColor, P.floor.fbSpeckle);
    const floorMat = this._mat({ color: P.floor.color, roughness: P.floor.roughness, metalness: P.floor.metalness }, texKey('floor'));
    const floor = new THREE.Mesh(new THREE.PlaneGeometry(S + 2, S + 2), floorMat);
    floor.rotation.x = -Math.PI / 2;
    floor.receiveShadow = true;
    this._add(floor);
    this.hitMeshes.push(floor);

    // 四周砖墙（贴图按场景着色）
    this._tex(texKey('brick'), P.wall.texUrl, 16, 1.25, P.wall.fbColor, P.wall.fbSpeckle);
    const brick = this._mat({ color: P.wall.color, roughness: P.wall.roughness, metalness: P.wall.metalness }, texKey('brick'));
    const wallT = 1;
    this._box(S + wallT * 2, H, wallT, 0, H / 2, -half - wallT / 2, brick);
    this._box(S + wallT * 2, H, wallT, 0, H / 2, half + wallT / 2, brick);
    this._box(wallT, H, S, -half - wallT / 2, H / 2, 0, brick);
    this._box(wallT, H, S, half + wallT / 2, H / 2, 0, brick);
    // 墙顶压沿（视觉）
    const capMat = this._mat({ color: P.conc.color, roughness: 0.85 });
    this._box(S + 3, 0.3, 2, 0, H + 0.15, -half - 0.5, capMat, false);
    this._box(S + 3, 0.3, 2, 0, H + 0.15, half + 0.5, capMat, false);

    // 掩体材质工厂：crate 带木纹贴图，其余用程序化斑点贴图，颜色按场景预设
    const coverMat = (type) => {
      const p = P[type] || P.conc;
      const key = texKey('cover-' + type);
      this._tex(key, p.texUrl || '', 1, 1, p.fbColor || '#888888', p.fbSpeckle || '60,50,40');
      return this._mat({ color: p.color, roughness: p.roughness, metalness: 0.02 }, key);
    };

    // 掩体布局（确定性，避开中央出生点）
    for (const [w, h, d, x, z, type] of P.covers) {
      this._box(w, h, d, x, h / 2, z, coverMat(type));
    }
    // 立柱
    for (const [x, z] of P.pillars) {
      this._box(1.2, H, 1.2, x, H / 2, z, coverMat('conc'));
    }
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