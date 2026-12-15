// 敌人：真人士兵模型（three.js 官方示例 Soldier.glb，骨骼动画）+ 方块兵降级、波次生成、追踪 AI、视线射击
'use strict';
class EnemyManager {
  constructor(scene, world, player) {
    this.scene = scene; this.world = world; this.player = player;
    this.enemies = [];
    this.hitMeshes = [];
    this.tracers = [];
    this.wave = 0; this.toSpawn = 0; this.spawnT = 0;
    this.spawnPts = world.spawnPoints();
    this.onKill = null; this.onWaveClear = null;
    // 真人模型：异步预载模板与动画；加载失败（如 file:// 协议）降级为方块兵
    this.template = null; this.animations = null;
    this.modelScale = 1;    // 模板缩放到约 1.78 米
    this._modelForwardAngle = 0;   // 模型局部前向角（加载时由髋部→脚趾标定）
    this.modelState = 'loading';   // loading | ready | fallback
    this._tmpV = new THREE.Vector3();
    this._proxyMat = new THREE.MeshBasicMaterial();
    // 命中代理盒几何体：所有敌人共享（死亡时不 dispose）
    this._proxyGeos = {
      head: new THREE.BoxGeometry(0.3, 0.3, 0.3),
      body: new THREE.BoxGeometry(0.56, 0.68, 0.36),
      legs: new THREE.BoxGeometry(0.44, 0.84, 0.32),
    };
    this._loadSoldier();
  }
  get aliveCount() { return this.enemies.filter((e) => !e.dead).length; }

  _loadSoldier() {
    new THREE.GLTFLoader().load('assets/models/Soldier.glb', (gltf) => {
      this.template = gltf.scene;
      this.animations = gltf.animations;
      // 按绑定姿势包围盒高度缩放到约 1.78 米
      const box = new THREE.Box3().setFromObject(this.template);
      this.modelScale = 1.78 / Math.max(0.01, box.max.y - box.min.y);
      this._calibrateForward(this.template);
      this.modelState = 'ready';
    }, undefined, () => {
      this.modelState = 'fallback';
      console.warn('[enemies] Soldier.glb 加载失败，降级为方块兵');
    });
  }

  // 骨骼名兼容查找：GLTFLoader 的 sanitizeNodeName 会把 "mixamorig:Hips" 的冒号
  // 去掉（运行时叫 mixamorigHips），但其他来源的模型可能保留冒号，两种都试。
  _findBone(root, name) {
    return root.getObjectByName(name) ||
      root.getObjectByName(name.replace(':', '')) ||
      root.getObjectByName('mixamorig:' + name.split(':').pop()) ||
      null;
  }

  // 标定模型局部前向：Mixamo 绑定中脚趾位于身体前方，用「髋部 → 双脚脚趾中点」
  // 的 XZ 向量求出模型前向角；朝向计算时扣除它，保证模型脸朝移动方向，
  // 不依赖对模型坐标系朝向的猜测。
  // 注：Soldier.glb 实测静止姿势前向 ≈ 179.3°（朝 -Z），不标定会背对玩家倒退。
  _calibrateForward(template) {
    const hips = this._findBone(template, 'mixamorig:Hips');
    const lt = this._findBone(template, 'mixamorig:LeftToeBase');
    const rt = this._findBone(template, 'mixamorig:RightToeBase');
    if (!hips || !lt || !rt) {
      console.warn('[enemies] 未找到 Hips/ToeBase 骨骼，前向标定跳过');
      return;
    }
    template.updateMatrixWorld(true);
    const ph = hips.getWorldPosition(new THREE.Vector3());
    const p1 = lt.getWorldPosition(new THREE.Vector3());
    const p2 = rt.getWorldPosition(new THREE.Vector3());
    const v = p1.add(p2).multiplyScalar(0.5).sub(ph);
    v.y = 0;
    if (v.lengthSq() > 0.0025) this._modelForwardAngle = Math.atan2(v.x, v.z);
  }

  // ---- 真人模型敌人：克隆模板 + 独立材质 + 骨骼动画 + 不可见命中代理盒 ----
  _soldierGLTF() {
    const g = new THREE.Group();
    const model = THREE.SkeletonUtils.clone(this.template);
    model.scale.setScalar(this.modelScale);
    const mats = [];
    model.traverse((o) => {
      if (o.isMesh) {
        o.castShadow = true;
        o.material = o.material.clone();   // 每敌人独立材质，受击闪红用
        mats.push(o.material);
      }
    });
    g.add(model);
    const mixer = new THREE.AnimationMixer(model);
    const actions = {};
    for (const clip of this.animations) actions[clip.name] = mixer.clipAction(clip);
    if (actions.Walk) actions.Walk.play();
    // 命中代理盒：r147 的 SkinnedMesh.raycast 不应用骨骼动画（绑定姿势问题），
    // 改用跟随关键骨骼世界位置的不可见盒做命中判定（visible=false 仍可被 Raycaster 命中）。
    const mk = (part) => {
      const m = new THREE.Mesh(this._proxyGeos[part], this._proxyMat);
      m.visible = false;
      m.userData = { isEnemy: true, part };
      g.add(m);
      return m;
    };
    const headP = mk('head'), bodyP = mk('body'), legsP = mk('legs');
    return {
      group: g, mats, isGLTF: true, mixer, actions, currentAnim: 'Walk',
      headP, bodyP, legsP,
      boneHead: this._findBone(model, 'mixamorig:Head'),
      boneSpine: this._findBone(model, 'mixamorig:Spine2'),
      boneHips: this._findBone(model, 'mixamorig:Hips'),
      all: [headP, bodyP, legsP],
    };
  }

  // 每帧把代理盒对齐到关键骨骼（世界坐标 -> 敌人组本地坐标）
  _updateProxies(e) {
    const g = e.group, v = this._tmpV;
    g.updateMatrixWorld(true);
    const place = (proxy, bone, dy, fallbackY) => {
      if (bone) {
        bone.getWorldPosition(v);
        proxy.position.copy(g.worldToLocal(v));
        proxy.position.y += dy;
      } else {
        proxy.position.set(0, fallbackY, 0);   // 骨骼缺失时的兜底位置，避免堆在脚下
      }
    };
    place(e.headP, e.boneHead, 0.05, 1.6);
    place(e.bodyP, e.boneSpine, 0, 1.15);
    place(e.legsP, e.boneHips, -0.42, 0.45);
    g.updateMatrixWorld(true);   // 同步代理盒世界矩阵，保证射线命中准确
  }

  // 动画切换（淡入淡出 0.25s）
  _switchAnim(e, name) {
    const next = e.actions[name];
    if (!next || e.currentAnim === name) return;
    const cur = e.actions[e.currentAnim];
    if (cur) cur.fadeOut(0.25);
    next.reset().fadeIn(0.25).play();
    e.currentAnim = name;
  }

  // ---- 方块兵降级模型（程序化建模、走路摆臂） ----
  _soldier(wave) {
    const g = new THREE.Group();
    const green = new THREE.MeshStandardMaterial({ color: 0x49573b, roughness: 0.85 });
    const dark = new THREE.MeshStandardMaterial({ color: 0x33302a, roughness: 0.8 });
    const skin = new THREE.MeshStandardMaterial({ color: 0xc59a76, roughness: 0.9 });
    const gunM = new THREE.MeshStandardMaterial({ color: 0x24262a, roughness: 0.5, metalness: 0.6 });
    const mats = [green, dark, skin, gunM];   // 每敌人独立材质，受击闪红用
    const B = (w, h, d, x, y, z, m, part) => {
      const b = new THREE.Mesh(new THREE.BoxGeometry(w, h, d), m);
      b.position.set(x, y, z);
      b.castShadow = true;
      b.userData = { isEnemy: true, part: part || 'body' };
      g.add(b);
      return b;
    };
    const legL = B(0.16, 0.78, 0.16, -0.11, 0.39, 0, dark, 'legs');
    const legR = B(0.16, 0.78, 0.16, 0.11, 0.39, 0, dark, 'legs');
    const torso = B(0.52, 0.62, 0.3, 0, 1.09, 0, green, 'body');
    const armL = B(0.13, 0.56, 0.13, -0.34, 1.12, 0.05, green, 'body');
    const armR = B(0.13, 0.56, 0.13, 0.34, 1.12, 0.05, green, 'body');
    const head = B(0.26, 0.28, 0.26, 0, 1.56, 0, skin, 'head');
    B(0.3, 0.12, 0.3, 0, 1.72, 0, dark, 'head');            // 钢盔
    B(0.08, 0.08, 0.5, 0.2, 1.15, 0.3, gunM, 'body');        // 枪（朝 +Z）
    return { group: g, mats, legL, legR, armL, armR, torso, head, all: [legL, legR, torso, armL, armR, head] };
  }

  startWave(n) {
    this.wave = n;
    this.toSpawn = CFG.enemy.count(n);
    this.spawnT = 0.5;
    AUDIO.wave();
  }

  _spawnOne() {
    // 选一个离玩家远的生成点
    let best = null, bestD = -1;
    for (let i = 0; i < 5; i++) {
      const p = this.spawnPts[(Math.random() * this.spawnPts.length) | 0];
      const d = this.player.distTo(p);
      if (d > bestD) { bestD = d; best = p; }
      if (d > 16) break;
    }
    const s = this.modelState === 'ready' ? this._soldierGLTF() : this._soldier();
    s.group.position.set(best.x + (Math.random() - 0.5) * 2, 0, best.z + (Math.random() - 0.5) * 2);
    this.world.collide(s.group.position, 0.45);
    this.scene.add(s.group);
    const e = {
      ...s, hp: CFG.enemy.hp(this.wave), dead: false, dyingT: 0,
      fireT: 1 + Math.random(), walkT: Math.random() * 10, hitT: 0,
    };
    for (const m of e.all) { m.userData.enemy = e; this.hitMeshes.push(m); }
    this.enemies.push(e);
  }

  _losClear(from, to) {
    const dir = to.clone().sub(from);
    const dist = dir.length();
    const rc = new THREE.Raycaster(from, dir.normalize(), 0.1, dist - 0.5);
    return rc.intersectObjects(this.world.hitMeshes, false).length === 0;
  }

  _enemyShoot(e) {
    const p = this.player;
    const w = this.wave, E = CFG.enemy;
    const dist = p.distTo(e.group.position);
    const origin = e.group.position.clone().add(new THREE.Vector3(0, 1.3, 0));
    const target = p.camera.position.clone();
    AUDIO.shot('enemy', { gain: Math.max(0.15, 1 - dist / 40) * 0.7, rate: 0.8 });
    const hit = Math.random() < E.accuracy(w) * (dist < E.burstRange ? 1.25 : 1);
    let end;
    if (hit) { p.damage(E.dmg(w)); end = target; }
    else {
      end = target.clone().add(new THREE.Vector3((Math.random() - 0.5) * 2.5, (Math.random() - 0.5) * 1.5, (Math.random() - 0.5) * 2.5));
    }
    const g = new THREE.BufferGeometry().setFromPoints([origin, end]);
    const line = new THREE.Line(g, new THREE.LineBasicMaterial({ color: 0xff9a5a, transparent: true, opacity: 0.7 }));
    this.scene.add(line);
    this.tracers.push({ obj: line, ttl: 0.07 });
  }

  damage(e, amount, part) {
    if (e.dead) return;
    e.hp -= amount;
    e.hitT = 0.12;
    for (const m of e.mats) if (m.emissive) m.emissive.setHex(0x881111);
    if (part === 'head') AUDIO.hitmark();
    if (e.hp <= 0) {
      e.dead = true; e.dyingT = 2.2;
      this.hitMeshes = this.hitMeshes.filter((m) => m.userData.enemy !== e);
      AUDIO.kill();
      if (this.onKill) this.onKill(e);
    }
  }

  update(dt) {
    if (this.modelState === 'loading') return;   // 真人模型未就绪时暂缓刷怪
    const E = CFG.enemy, p = this.player;
    // 生成
    if (this.toSpawn > 0) {
      this.spawnT -= dt;
      if (this.spawnT <= 0 && this.aliveCount < E.maxAlive) {
        this.spawnT = 1.1;
        this._spawnOne();
        this.toSpawn--;
      }
    }
    // 个体更新
    for (let i = this.enemies.length - 1; i >= 0; i--) {
      const e = this.enemies[i];
      if (e.hitT > 0) { e.hitT -= dt; if (e.hitT <= 0) e.mats.forEach((m) => { if (m.emissive) m.emissive.setHex(0x000000); }); }
      if (e.dead) {
        // 倒地动画（骨骼动画冻结在当前姿势），然后移除
        e.dyingT -= dt;
        e.group.rotation.x = Math.max(-Math.PI / 2, e.group.rotation.x - dt * 5);
        if (e.dyingT < 0.6) e.group.position.y -= dt * 0.8;
        if (e.dyingT <= 0) {
          this.scene.remove(e.group);
          if (e.isGLTF) {
            // geometry 与模板共享，只释放克隆出来的材质
            e.mats.forEach((m) => m.dispose());
          } else {
            e.group.traverse((o) => { o.geometry?.dispose(); });
          }
          this.enemies.splice(i, 1);
        }
        continue;
      }
      if (e.isGLTF) e.mixer.update(dt);
      const pos = e.group.position;
      const dx = p.pos.x - pos.x, dz = p.pos.z - pos.z;
      const dist = Math.hypot(dx, dz);
      e.group.rotation.y = Math.atan2(dx, dz) - this._modelForwardAngle;
      const speed = E.speed(this.wave) * (dist > E.burstRange ? 1 : 0.25);
      if (dist > E.burstRange * 0.8) {
        // 追踪 + 轻微蛇形，避免一字长龙
        e.walkT += dt * 6;
        const side = Math.sin(e.walkT * 0.7) * 0.35;
        const nx = dx / (dist || 1), nz = dz / (dist || 1);
        pos.x += (nx + -nz * side) * speed * dt;
        pos.z += (nz + nx * side) * speed * dt;
        // 同类 separation
        for (const o of this.enemies) {
          if (o === e || o.dead) continue;
          const ox = pos.x - o.group.position.x, oz = pos.z - o.group.position.z;
          const d2 = ox * ox + oz * oz;
          if (d2 < 0.81 && d2 > 1e-6) {
            const d = Math.sqrt(d2);
            pos.x += (ox / d) * (0.9 - d) * 0.5;
            pos.z += (oz / d) * (0.9 - d) * 0.5;
          }
        }
        this.world.collide(pos, 0.45);
        if (e.isGLTF) {
          // 行走动画：速度越快步频越快
          const walk = e.actions.Walk;
          if (walk) walk.timeScale = THREE.MathUtils.clamp(speed / 1.6, 0.7, 1.8);
          this._switchAnim(e, 'Walk');
        } else {
          // 摆臂走路动画
          const sw = Math.sin(e.walkT) * 0.55;
          e.legL.rotation.x = sw; e.legR.rotation.x = -sw;
          e.armL.rotation.x = -sw * 0.7; e.armR.rotation.x = sw * 0.7;
        }
      } else {
        if (e.isGLTF) {
          this._switchAnim(e, 'Idle');
        } else {
          e.legL.rotation.x = 0; e.legR.rotation.x = 0;
        }
      }
      if (e.isGLTF) this._updateProxies(e);
      // 射击
      e.fireT -= dt;
      if (e.fireT <= 0 && dist < E.fireRange && p.alive) {
        const eye = pos.clone().add(new THREE.Vector3(0, 1.4, 0));
        if (this._losClear(eye, p.camera.position)) {
          this._enemyShoot(e);
          e.fireT = E.fireGap(this.wave) * (0.75 + Math.random() * 0.5);
        } else {
          e.fireT = 0.3;
        }
      }
    }
    // 敌弹 tracer 寿命
    for (let i = this.tracers.length - 1; i >= 0; i--) {
      this.tracers[i].ttl -= dt;
      if (this.tracers[i].ttl <= 0) {
        const t = this.tracers[i].obj;
        this.scene.remove(t); t.geometry.dispose(); t.material.dispose();
        this.tracers.splice(i, 1);
      }
    }
    // 波次清空判定
    if (this.onWaveClear && this.toSpawn === 0 && this.aliveCount === 0 && this.wave > 0) {
      const cb = this.onWaveClear; this.onWaveClear = null;
      cb(this.wave);
    }
  }
}