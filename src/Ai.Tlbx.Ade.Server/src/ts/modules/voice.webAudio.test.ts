import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import { expect, it, vi } from 'vitest';
const source = (name: string) =>
  readFileSync(new URL('../../static/js/' + name + '.js', import.meta.url), 'utf8');

async function audio() {
  const nodes: any[] = [];
  class Node {
    port = { postMessage: vi.fn() };
    connect = vi.fn();
    disconnect = vi.fn();
    constructor() {
      nodes.push(this);
    }
  }
  const filter = () => ({
    connect: vi.fn(),
    disconnect: vi.fn(),
    frequency: {},
    gain: {},
    threshold: {},
    knee: {},
    ratio: {},
    attack: {},
    release: {},
  });
  const window: any = {
    addEventListener: vi.fn(),
    AudioContext: class {
      sampleRate = 48000;
      state = 'running';
      audioWorklet = { addModule: vi.fn() };
      createGain = filter;
      createBiquadFilter = filter;
      createMediaStreamSource = filter;
      createDynamicsCompressor = filter;
    },
  };
  const getUserMedia = vi.fn();
  runInNewContext(source('webAudioAccess'), {
    window,
    navigator: { mediaDevices: { getUserMedia } },
    AudioWorkletNode: Node,
    performance,
    setTimeout,
    clearTimeout,
    atob,
    btoa,
  });
  expect(await window.initAudioWithUserInteraction()).toBe(true);
  return { window, getUserMedia, nodes };
}
it('releases a microphone acquired after cancellation', async () => {
  const { window, getUserMedia } = await audio();
  const permission = Promise.withResolvers<any>();
  const stop = vi.fn();
  getUserMedia.mockReturnValue(permission.promise);
  const start = window.startRecording(vi.fn());
  await vi.waitFor(() => expect(getUserMedia).toHaveBeenCalledOnce());
  await window.stopRecording();
  permission.resolve({ getTracks: () => [{ stop }] });
  expect(await start).toBe(false);
  expect(stop).toHaveBeenCalledOnce();
});
it('draining a stopped recorder cannot disconnect a newer stream', async () => {
  const { window, getUserMedia, nodes } = await audio();
  const first = vi.fn(),
    second = vi.fn();
  getUserMedia
    .mockResolvedValueOnce({ getTracks: () => [{ stop: first }] })
    .mockResolvedValueOnce({ getTracks: () => [{ stop: second }] });
  expect(await window.startRecording(vi.fn())).toBe(true);
  const stop = window.stopRecording();
  expect(await window.startRecording(vi.fn())).toBe(true);
  nodes[1].port.onmessage({ data: { stopped: true } });
  await stop;
  expect(first).toHaveBeenCalledOnce();
  expect(second).not.toHaveBeenCalled();
  expect(nodes[2].disconnect).not.toHaveBeenCalled();
  const final = window.stopRecording();
  nodes[2].port.onmessage({ data: { stopped: true } });
  await final;
  expect(second).toHaveBeenCalledOnce();
});
it('clears playback without dropping the next audio packet', async () => {
  const { window, nodes } = await audio();
  const pending = window.playAudio('AAA=');
  await window.stopAudioPlayback();
  await pending;
  expect(await window.playAudio('AAA=')).toBe(true);
  expect(nodes[0].disconnect).not.toHaveBeenCalled();
  expect(nodes[0].port.postMessage).toHaveBeenCalledTimes(2);
});
it('drains even a short playback buffer and terminates the worklet', () => {
  let Playback: any;
  runInNewContext(source('audio-processor'), {
    AudioWorkletProcessor: class {
      port = {};
    },
    registerProcessor: (name: string, ctor: any) => {
      if (name === 'playback-processor') Playback = ctor;
    },
  });
  const worklet = new Playback();
  worklet.port.onmessage({ data: { audioData: new Float32Array(80).fill(0.5) } });
  worklet.port.onmessage({ data: { command: 'stop' } });
  const output = new Float32Array(128);
  expect(worklet.process([], [[output]])).toBe(true);
  expect(output.some((x) => x !== 0)).toBe(true);
  expect(worklet.process([], [[output]])).toBe(false);
});
