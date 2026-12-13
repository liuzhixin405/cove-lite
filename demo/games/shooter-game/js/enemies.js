// 敌人：方块士兵（程序化建模、走路摆臂、死亡倒地）、波次生成、追踪 AI、视线射击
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
  }
  get aliveCount() { return this.enemies.filter((e) => !e.dead).length; }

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
    const s = this._soldier(this.wave);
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
    for (const m of e.mats) m.emissive = m.emissive || new THREE.Color();
    e.mats.forEach((m) => m.emissive.setHex(0x881111));
    if (part === 'head') AUDIO.hitmark();
    if (e.hp <= 0) {
      e.dead = true; e.dyingT = 2.2;
      this.hitMeshes = this.hitMeshes.filter((m) => m.userData.enemy !== e);
      AUDIO.kill();
      if (this.onKill) this.onKill(e);
    }
  }

  update(dt) {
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
      if (e.hitT > 0) { e.hitT -= dt; if (e.hitT <= 0) e.mats.forEach((m) => m.emissive.setHex(0x000000)); }
      if (e.dead) {
        // 倒地动画，然后移除
        e.dyingT -= dt;
        e.group.rotation.x = Math.max(-Math.PI / 2, e.group.rotation.x - dt * 5);
        if (e.dyingT < 0.6) e.group.position.y -= dt * 0.8;
        if (e.dyingT <= 0) {
          this.scene.remove(e.group);
          e.group.traverse((o) => { o.geometry?.dispose(); });
          this.enemies.splice(i, 1);
        }
        continue;
      }
      const pos = e.group.position;
      const dx = p.pos.x - pos.x, dz = p.pos.z - pos.z;
      const dist = Math.hypot(dx, dz);
      e.group.rotation.y = Math.atan2(dx, dz);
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
        // 摆臂走路动画
        const sw = Math.sin(e.walkT) * 0.55;
        e.legL.rotation.x = sw; e.legR.rotation.x = -sw;
        e.armL.rotation.x = -sw * 0.7; e.armR.rotation.x = sw * 0.7;
      } else {
        e.legL.rotation.x = 0; e.legR.rotation.x = 0;
      }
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