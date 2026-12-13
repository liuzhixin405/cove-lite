// HUD：准星（随扩散张开）、命中标记、血条、弹药、波次、击杀数、受击红屏、波次横幅
'use strict';
class Hud {
  constructor() {
    const $ = (id) => document.getElementById(id);
    this.el = {
      crosshair: $('crosshair'), chLines: document.querySelectorAll('.ch-line'),
      hitmark: $('hitmark'), hpBar: $('hpbar'), hpText: $('hptext'),
      ammo: $('ammo'), ammoReserve: $('ammoReserve'), wname: $('wname'), reload: $('reloadTip'),
      wave: $('waveInfo'), kills: $('killsInfo'), dmg: $('damageFlash'),
      banner: $('waveBanner'), bannerText: $('bannerText'),
    };
    this._hitT = 0; this._dmgT = 0; this._bannerT = 0;
  }
  setSpread(spread) {
    const px = 5 + spread * 900;
    const dirs = [[0, -1], [0, 1], [-1, 0], [1, 0]];
    this.el.chLines.forEach((l, i) => {
      const [dx, dy] = dirs[i];
      l.style.transform = `translate(${dx * px}px, ${dy * px}px)`;
    });
  }
  setHealth(hp, max) {
    const r = Math.max(0, hp / max);
    this.el.hpBar.style.width = (r * 100).toFixed(1) + '%';
    this.el.hpText.textContent = Math.ceil(hp);
    this.el.hpBar.classList.toggle('low', r < 0.3);
  }
  setAmmo(info) {
    this.el.ammo.textContent = info.reloading ? '--' : info.mag;
    this.el.ammoReserve.textContent = '/ ' + info.reserve;
    this.el.wname.textContent = info.name + (info.auto ? ' ⚙全自动' : '');
    this.el.reload.style.opacity = info.reloading ? 1 : 0;
  }
  setWave(wave, remaining) {
    this.el.wave.textContent = `第 ${wave} 波 · 剩余 ${remaining}`;
  }
  setKills(n) { this.el.kills.textContent = `击杀 ${n}`; }
  hitmark(head) {
    this._hitT = 0.12;
    this.el.hitmark.classList.add('show');
    this.el.hitmark.classList.toggle('head', !!head);
  }
  damageFlash() { this._dmgT = 0.25; this.el.dmg.style.opacity = 0.55; }
  banner(text) {
    this._bannerT = 2.2;
    this.el.bannerText.textContent = text;
    this.el.banner.style.opacity = 1;
  }
  update(dt) {
    if (this._hitT > 0) { this._hitT -= dt; if (this._hitT <= 0) this.el.hitmark.classList.remove('show'); }
    if (this._dmgT > 0) {
      this._dmgT -= dt;
      this.el.dmg.style.opacity = Math.max(0, this._dmgT * 2.2);
    }
    if (this._bannerT > 0) {
      this._bannerT -= dt;
      if (this._bannerT < 0.6) this.el.banner.style.opacity = Math.max(0, this._bannerT / 0.6);
    }
  }
}