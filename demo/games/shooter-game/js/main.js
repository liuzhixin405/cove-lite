// 主入口：渲染器/场景/相机、状态机（菜单/游玩/暂停/死亡）、波次推进、指针锁定
'use strict';
(function () {
  const app = document.getElementById('app');
  const renderer = new THREE.WebGLRenderer({ antialias: true, powerPreference: 'high-performance' });
  renderer.setPixelRatio(Math.min(devicePixelRatio, 2));
  renderer.setSize(innerWidth, innerHeight);
  renderer.shadowMap.enabled = true;
  renderer.shadowMap.type = THREE.PCFSoftShadowMap;
  renderer.outputEncoding = THREE.sRGBEncoding;
  renderer.toneMapping = THREE.ACESFilmicToneMapping;
  renderer.toneMappingExposure = 1.05;
  app.appendChild(renderer.domElement);

  const camera = new THREE.PerspectiveCamera(75, innerWidth / innerHeight, 0.05, 600);
  camera.rotation.order = 'YXZ';

  const scene = new THREE.Scene();
  const world = new World(scene);
  world.build();
  const player = new Player(camera, world);
  const enemies = new EnemyManager(scene, world, player);
  const weapon = new WeaponMgr(camera, scene, world, player, enemies);
  const hud = new Hud();
  weapon.onResize(innerWidth / innerHeight);

  // ---- 状态机 ----
  let state = 'menu';          // menu | playing | paused | dead
  let kills = 0;
  let betweenT = -1;           // 波次间歇计时
  let prevHp = player.hp;

  const $ = (id) => document.getElementById(id);
  const menu = $('menu'), death = $('death');
  const menuTitle = $('menuTitle'), startBtn = $('startBtn');

  enemies.onKill = () => { kills++; hud.setKills(kills); };
  weapon.onHit = (part) => hud.hitmark(part === 'head');
  enemies.onWaveClear = (w) => {
    hud.banner(`第 ${w} 波 清除！`);
    betweenT = 3.0;
  };

  function startWave(n) {
    enemies.startWave(n);
    hud.banner(`第 ${n} 波`);
  }
  function startGame() {
    AUDIO.init();
    menu.style.display = 'none';
    death.style.display = 'none';
    state = 'playing';
    renderer.domElement.requestPointerLock();
    if (enemies.wave === 0) startWave(1);
  }
  function pauseGame() {
    if (state !== 'playing') return;
    state = 'paused';
    menuTitle.textContent = '已暂停';
    startBtn.textContent = '点击继续';
    menu.style.display = 'flex';
  }
  function die() {
    state = 'dead';
    document.exitPointerLock();
    $('deathStats').textContent = `坚持到第 ${enemies.wave} 波 · 击杀 ${kills} 人`;
    death.style.display = 'flex';
  }
  startBtn.addEventListener('click', () => {
    if (state === 'paused') {
      menu.style.display = 'none';
      state = 'playing';
      renderer.domElement.requestPointerLock();
    } else {
      startGame();
    }
  });
  $('retryBtn').addEventListener('click', () => location.reload());
  document.addEventListener('pointerlockchange', () => {
    if (!document.pointerLockElement && state === 'playing') pauseGame();
  });

  // ---- 主循环 ----
  const clock = new THREE.Clock();
  function loop() {
    requestAnimationFrame(loop);
    const dt = Math.min(clock.getDelta(), 0.05);
    if (state === 'playing') {
      player.update(dt);
      // 相机后坐力（玩家 update 之后叠加）
      camera.rotation.x += weapon.recoilPitch;
      camera.rotation.y += weapon.recoilYaw;
      weapon.update(dt);
      enemies.update(dt);
      // 波次间歇 → 下一波
      if (betweenT > 0) {
        betweenT -= dt;
        if (betweenT <= 0) { betweenT = -1; startWave(enemies.wave + 1); }
      }
      // HUD 同步
      hud.setHealth(player.hp, CFG.player.hp);
      hud.setAmmo(weapon.hudInfo());
      hud.setSpread(weapon.currentSpread());
      hud.setWave(enemies.wave, enemies.aliveCount + enemies.toSpawn);
      hud.setKills(kills);
      if (player.hp < prevHp) hud.damageFlash();
      prevHp = player.hp;
      if (!player.alive) die();
    }
    hud.update(dt);
    renderer.render(scene, camera);
    weapon.render(renderer);   // 视图模型第二遍渲染（防穿墙）
  }
  loop();

  addEventListener('resize', () => {
    camera.aspect = innerWidth / innerHeight;
    camera.updateProjectionMatrix();
    renderer.setSize(innerWidth, innerHeight);
    weapon.onResize(innerWidth / innerHeight);
  });
})();