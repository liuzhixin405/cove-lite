// 全局配置：所有可调参数集中在这里
'use strict';
const CFG = {
  arena: { size: 64, wallH: 5 },          // 场地尺寸（米）与围墙高
  player: {
    eyeH: 1.7, radius: 0.45,
    walk: 5.2, sprint: 7.6, jump: 5.4, gravity: 14,
    hp: 100, regenDelay: 5, regenRate: 6, // 脱战 N 秒后回血
  },
  weapons: {
    rifle: {
      name: 'AK 步枪', sound: 'sks', dmg: 26, rof: 0.11, auto: true,
      mag: 30, reserve: 90, reload: 2.2, spread: 0.010, spreadGrow: 0.006, recoil: 0.014,
    },
    shotgun: {
      name: '霰弹枪', sound: 'shotty', dmg: 9, pellets: 8, rof: 0.95, auto: false,
      mag: 6, reserve: 24, reload: 3.0, spread: 0.045, spreadGrow: 0, recoil: 0.05,
    },
    pistol: {
      name: 'CZ 手枪', sound: 'cz', dmg: 22, rof: 0.18, auto: false,
      mag: 12, reserve: 48, reload: 1.6, spread: 0.006, spreadGrow: 0.004, recoil: 0.010,
    },
  },
  enemy: {
    hp: (w) => 55 + 12 * (w - 1),
    speed: (w) => 1.5 + 0.18 * (w - 1),
    dmg: (w) => 6 + 2 * (w - 1),
    fireGap: (w) => Math.max(0.9, 2.2 - 0.15 * w),
    accuracy: (w) => Math.min(0.75, 0.30 + 0.05 * w),
    fireRange: 26, burstRange: 3.5,   // 近身后不再开枪
    count: (w) => 4 + 2 * (w - 1),
    maxAlive: 10,
  },
  fog: { color: 0xbcc8d6, near: 30, far: 110 },
  sun: { elevation: 24, azimuth: 140 },
};