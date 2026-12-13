// 音频：真实枪声 WAV（fetch 加载，file:// 下自动退化为程序化音效）+ Web Audio 程序化音效
'use strict';
class AudioMgr {
  constructor() {
    this.ctx = null;
    this.buffers = {};        // 加载成功的枪声
    this.failed = {};         // 加载失败的枪声 -> 用程序化合成
    this.master = null;
    this.noiseBuf = null;
  }
  // 用户手势后调用：创建 AudioContext 并预载枪声 WAV
  init() {
    this.ensure();
    this.loadAll();
  }
  ensure() {
    if (this.ctx) { if (this.ctx.state === 'suspended') this.ctx.resume(); return; }
    const AC = window.AudioContext || window.webkitAudioContext;
    if (!AC) return;
    this.ctx = new AC();
    this.master = this.ctx.createGain();
    this.master.gain.value = 0.9;
    this.master.connect(this.ctx.destination);
    // 预生成 1 秒白噪声，供程序化音效复用
    const n = this.ctx.sampleRate;
    this.noiseBuf = this.ctx.createBuffer(1, n, n);
    const d = this.noiseBuf.getChannelData(0);
    for (let i = 0; i < n; i++) d[i] = Math.random() * 2 - 1;
  }
  async loadAll() {
    this.ensure();
    if (!this.ctx) return;
    const files = { rifle: 'sks', shotgun: 'shotty', pistol: 'cz', enemy: 'mosin' };
    await Promise.all(Object.entries(files).map(async ([key, name]) => {
      try {
        const resp = await fetch('assets/sounds/sounds/' + name + '.wav');
        if (!resp.ok) throw new Error(resp.status);
        const arr = await resp.arrayBuffer();
        this.buffers[key] = await this.ctx.decodeAudioData(arr);
      } catch (e) {
        this.failed[key] = true;   // file:// 被 CORS 拦截等情况，退化合成
      }
    }));
  }
  // 枪声：优先真实 WAV；失败则合成（噪声爆发 + 低通扫描 + 体低音）
  shot(key, opts = {}) {
    this.ensure();
    if (!this.ctx) return;
    const { gain = 1, rate = 1 } = opts;
    if (this.buffers[key]) {
      const src = this.ctx.createBufferSource();
      src.buffer = this.buffers[key];
      src.playbackRate.value = rate * (0.96 + Math.random() * 0.08);
      const g = this.ctx.createGain(); g.gain.value = gain;
      src.connect(g); g.connect(this.master); src.start();
      return;
    }
    const t = this.ctx.currentTime;
    const src = this.ctx.createBufferSource(); src.buffer = this.noiseBuf;
    const lp = this.ctx.createBiquadFilter(); lp.type = 'lowpass';
    lp.frequency.setValueAtTime(5200 * rate, t);
    lp.frequency.exponentialRampToValueAtTime(300, t + 0.16);
    const g = this.ctx.createGain();
    g.gain.setValueAtTime(0.9 * gain, t);
    g.gain.exponentialRampToValueAtTime(0.001, t + 0.22);
    src.connect(lp); lp.connect(g); g.connect(this.master);
    src.start(t, Math.random()); src.stop(t + 0.25);
    const osc = this.ctx.createOscillator(); osc.type = 'sine';   // 低频“砰”
    osc.frequency.setValueAtTime(150 * rate, t);
    osc.frequency.exponentialRampToValueAtTime(45, t + 0.12);
    const og = this.ctx.createGain();
    og.gain.setValueAtTime(0.7 * gain, t);
    og.gain.exponentialRampToValueAtTime(0.001, t + 0.14);
    osc.connect(og); og.connect(this.master); osc.start(t); osc.stop(t + 0.15);
  }
  // 程序化小音效
  blip(freq, dur, gain, type = 'square') {
    this.ensure();
    if (!this.ctx) return;
    const t = this.ctx.currentTime;
    const o = this.ctx.createOscillator(); o.type = type; o.frequency.value = freq;
    const g = this.ctx.createGain();
    g.gain.setValueAtTime(gain, t);
    g.gain.exponentialRampToValueAtTime(0.0001, t + dur);
    o.connect(g); g.connect(this.master); o.start(t); o.stop(t + dur);
  }
  hitmark()   { this.blip(1200, 0.05, 0.15); }
  kill()      { this.blip(700, 0.08, 0.2); this.blip(1050, 0.1, 0.15, 'sine'); }
  empty()     { this.blip(220, 0.04, 0.12); }
  reloadStart(){ this.blip(500, 0.06, 0.12, 'triangle'); }
  reloadEnd() { this.blip(900, 0.05, 0.14, 'triangle'); }
  hurt()      { this.blip(140, 0.15, 0.3, 'sawtooth'); }
  wave()      { this.blip(440, 0.12, 0.2, 'sine'); this.blip(660, 0.18, 0.2, 'sine'); }
}
const AUDIO = new AudioMgr();