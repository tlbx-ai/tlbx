// webAudioAccess.js - Adapted for tlbx Voice Assistant
// Simplified version using callbacks instead of DotNet interop

let mediaStream = null;
let mediaStreamSource = null;
let audioWorkletNode = null;
let playbackWorkletNode = null;
let isRecording = false;
let audioContext = null;
let audioInitialized = false;
let audioContextSampleRate = 48000;
let recordingGeneration = 0;
let playbackGeneration = 0;
let idleSuspendTimer = null;

function cancelIdleAudioSuspend() {
  if (idleSuspendTimer !== null) {
    clearTimeout(idleSuspendTimer);
    idleSuspendTimer = null;
  }
}

function scheduleIdleAudioSuspend(delayMs) {
  cancelIdleAudioSuspend();
  if (!audioContext || isRecording) return;
  idleSuspendTimer = setTimeout(() => {
    idleSuspendTimer = null;
    if (!audioContext || isRecording || audioContext.state !== 'running') return;
    try {
      Promise.resolve(audioContext.suspend?.()).catch(() => {});
    } catch { }
  }, delayMs);
}
let onRecordingStateCallback = null;
let onErrorCallback = null;

// Debug counters
let audioFrameCounter = 0;
let lastFrameTime = 0;

// Processing nodes
let deEsserNode = null;
let compressorNode = null;
let makeupGainNode = null;

async function loadAudioWorkletModules() {
  if (!audioContext) {
    console.error('Cannot load audio worklet: audioContext is null');
    return false;
  }

  try {
    await audioContext.audioWorklet.addModule('./js/audio-processor.js');
    console.log('AudioWorklet modules loaded successfully');
    return true;
  } catch (err) {
    if (err.message && (err.message.includes('already been added') || err.message.includes('has been already registered'))) {
      console.warn('AudioWorklet module loading warning (likely already loaded):', err.message);
      return true;
    }
    console.error('Failed to load AudioWorklet module:', err);
    return false;
  }
}

function disconnectPlayback() {
  playbackWorkletNode?.disconnect();
  playbackWorkletNode = null;
}

async function initAudioWithUserInteraction() {
  try {
    console.log('Initializing audio with user interaction');

    if (!audioContext || audioContext.sampleRate !== audioContextSampleRate) {
      if (audioContext) {
        await audioContext.close();
      }
      audioContext = new (window.AudioContext || window.webkitAudioContext)({ sampleRate: audioContextSampleRate });
      console.log('AudioContext created', { sampleRate: audioContext.sampleRate, state: audioContext.state });
    }

    if (audioContext.state === 'suspended') {
      await audioContext.resume();
      console.log('AudioContext resumed', { state: audioContext.state });
    }

    if (!navigator.mediaDevices?.getUserMedia) {
      throw new Error("This browser doesn't support accessing the microphone.");
    }

    if (!await loadAudioWorkletModules()) {
      throw new Error('Failed to load AudioWorklet modules');
    }

    // Setup Playback Worklet Node
    disconnectPlayback();

    try {
      playbackWorkletNode = new AudioWorkletNode(audioContext, 'playback-processor');
      playbackWorkletNode.onprocessorerror = (event) => {
        console.error('PlaybackProcessor error:', event);
        onErrorCallback?.('Playback processor error occurred.');
      };
      playbackWorkletNode.connect(audioContext.destination);
      console.log('PlaybackProcessor node created and connected.');
    } catch (nodeError) {
      console.error('Failed to create or connect PlaybackProcessor node:', nodeError);
      throw new Error(`Failed to initialize playback processor: ${nodeError.message}`);
    }

    audioInitialized = true;
    console.log('Audio system fully initialized');
    return true;
  } catch (error) {
    console.error('Audio initialization error:', error);
    onErrorCallback?.(`Audio initialization failed: ${error.message}`);
    audioInitialized = false;

    disconnectPlayback();
    if (audioContext && audioContext.state !== 'closed') {
      await audioContext.close();
      audioContext = null;
    }
    return false;
  }
}

async function requestMicrophonePermissionAndGetDevices() {
  try {
    console.log('Requesting microphone permission');

    if (!await initAudioWithUserInteraction()) {
      throw new Error('Failed to initialize audio system');
    }

    const tempStream = await navigator.mediaDevices.getUserMedia({
      audio: {
        sampleRate: { ideal: 48000, min: 44100 },
        echoCancellation: false,
        noiseSuppression: false,
        autoGainControl: false
      }
    });

    tempStream.getTracks().forEach(track => track.stop());
    console.log('Microphone permission granted');

    return await getAvailableMicrophones();
  } catch (permErr) {
    if (permErr.name === 'NotAllowedError' || permErr.name === 'PermissionDeniedError') {
      throw new Error('Microphone permission denied.');
    } else if (permErr.name === 'NotFoundError') {
      throw new Error('No microphone detected.');
    } else {
      throw new Error(`Failed to request microphone permission: ${permErr.message}`);
    }
  }
}

async function getAvailableMicrophones() {
  try {
    const devices = await navigator.mediaDevices.enumerateDevices();
    const audioInputs = devices.filter(device => device.kind === 'audioinput');
    return audioInputs.map((device, index) => ({
      id: device.deviceId,
      name: device.label || `Microphone ${device.deviceId.substring(0, 8)}`,
      isDefault: index === 0 || device.deviceId === 'default'
    }));
  } catch (error) {
    console.error('Error getting available microphones:', error);
    return [];
  }
}

async function ensureAudioContextResumed() {
  if (!audioContext) {
    try {
      audioContext = new (window.AudioContext || window.webkitAudioContext)({ sampleRate: audioContextSampleRate });
      await loadAudioWorkletModules();
      if (!playbackWorkletNode && audioContext.state !== 'closed') {
        playbackWorkletNode = new AudioWorkletNode(audioContext, 'playback-processor');
        playbackWorkletNode.connect(audioContext.destination);
      }
    } catch (initErr) {
      console.error('Failed to reinitialize AudioContext:', initErr);
      return false;
    }
  }

  if (audioContext.state === 'suspended') {
    try {
      await audioContext.resume();
    } catch (error) {
      console.error('Failed to resume AudioContext:', error);
      return false;
    }
  }

  return audioContext.state === 'running';
}

async function prepareRecording(generation) {
  if (!(await ensureAudioContextResumed())) {
    console.error('Cannot start recording: AudioContext not running');
    onErrorCallback?.('Cannot start recording: AudioContext is not active.');
    return false;
  }

  if (generation !== recordingGeneration) return false;
  if (!audioInitialized) {
    const ok = await initAudioWithUserInteraction();
    if (!ok) {
      onErrorCallback?.('Audio system not initialized.');
      return false;
    }
  }

  return generation === recordingGeneration;
}

async function startRecording(callback, intervalMs = 500, deviceId = null, targetSampleRate = 24000) {
  console.log('Attempting to start recording', { intervalMs, deviceId, targetSampleRate });

  if (isRecording) return false;
  const generation = ++recordingGeneration;

  if (!(await prepareRecording(generation))) return false;

  try {
    const constraints = {
      audio: {
        channelCount: 1,
        sampleRate: { ideal: 48000, min: 44100 },
        echoCancellation: true,
        noiseSuppression: true,
        autoGainControl: true,
        ...(deviceId && { deviceId: { exact: deviceId } })
      },
      video: false
    };

    const stream = await navigator.mediaDevices.getUserMedia(constraints);
    if (generation !== recordingGeneration) {
      stream.getTracks().forEach(track => track.stop());
      return false;
    }
    mediaStream = stream;
    console.log('Media stream obtained', { active: mediaStream.active });

    // Create recorder worklet
    audioWorkletNode = new AudioWorkletNode(audioContext, 'audio-recorder-processor', {
      processorOptions: {
        targetSampleRate: targetSampleRate,
        captureSampleRate: audioContextSampleRate
      }
    });

    audioWorkletNode.onprocessorerror = (e) => {
      console.error('Recorder processor error:', e);
    };

    // Create processing chain
    deEsserNode = audioContext.createBiquadFilter();
    deEsserNode.type = 'highshelf';
    deEsserNode.frequency.value = 5500;
    deEsserNode.gain.value = -4;

    makeupGainNode = audioContext.createGain();
    makeupGainNode.gain.value = 1.5;

    compressorNode = audioContext.createDynamicsCompressor();
    compressorNode.threshold.value = -18;
    compressorNode.knee.value = 6;
    compressorNode.ratio.value = 8;
    compressorNode.attack.value = 0.002;
    compressorNode.release.value = 0.1;

    // Setup message handling
    audioFrameCounter = 0;
    lastFrameTime = performance.now();
    audioWorkletNode.port.onmessage = (event) => {
      if (event.data.audioData) {
        const pcm16Data = event.data.audioData;
        const buffer = pcm16Data.buffer;
        const bytes = new Uint8Array(buffer);

        audioFrameCounter++;
        const now = performance.now();
        const elapsed = now - lastFrameTime;
        lastFrameTime = now;

        // Only log every 10th frame to reduce console spam
        if (audioFrameCounter % 10 === 0) {
          console.log(`[WebAudio] Frame #${audioFrameCounter}: ${bytes.byteLength} bytes, ${elapsed.toFixed(0)}ms avg`);
        }

        let binary = '';
        for (let i = 0; i < bytes.byteLength; i++) {
          binary += String.fromCharCode(bytes[i]);
        }
        const base64Audio = btoa(binary);

        if (callback) {
          callback(base64Audio);
        } else {
          console.warn('[WebAudio] No callback registered for audio data!');
        }
      }
    };

    mediaStreamSource = audioContext.createMediaStreamSource(mediaStream);

    // Connect chain: source -> de-esser -> gain -> compressor -> recorder
    mediaStreamSource.connect(deEsserNode);
    deEsserNode.connect(makeupGainNode);
    makeupGainNode.connect(compressorNode);
    compressorNode.connect(audioWorkletNode);

    isRecording = true;
    cancelIdleAudioSuspend();
    console.log('Recording started successfully');
    onRecordingStateCallback?.(true);
    return true;
  } catch (error) {
    if (generation !== recordingGeneration) return false;
    console.error('Error starting recording:', error);
    void stopRecording();
    onRecordingStateCallback?.(false);
    onErrorCallback?.(`Failed to start recording: ${error.message}`);

    return false;
  }
}

async function stopRecording() {
  ++recordingGeneration;
  const recorder = audioWorkletNode;
  const stream = mediaStream;
  const nodes = [mediaStreamSource, deEsserNode, compressorNode, makeupGainNode];
  mediaStreamSource = deEsserNode = compressorNode = makeupGainNode = null;
  audioWorkletNode = mediaStream = null;
  const wasRecording = isRecording;
  isRecording = false;
  for (const node of nodes) {
    try { node?.disconnect(); } catch { }
  }
  stream?.getTracks().forEach(track => track.stop());
  if (wasRecording) onRecordingStateCallback?.(false);
  if (!recorder) return;

  // Drain only the detached recorder, even if a new capture starts immediately.
  try {
    await new Promise(resolve => {
      const timer = setTimeout(resolve, 200);
      const forward = recorder.port.onmessage;
      recorder.port.onmessage = event => {
        if (event.data.audioData) forward?.(event);
        if (event.data.stopped) {
          clearTimeout(timer);
          resolve();
        }
      };
      recorder.port.postMessage({ command: 'stop' });
    });
  } finally {
    recorder.port.onmessage = null;
    recorder.disconnect();
    scheduleIdleAudioSuspend(500);
  }
}

function pcm16Base64ToFloat32(base64Audio) {
  try {
    const binaryString = atob(base64Audio);
    const len = binaryString.length;
    const bytes = new Uint8Array(len);
    for (let i = 0; i < len; i++) {
      bytes[i] = binaryString.charCodeAt(i);
    }
    const pcm16 = new Int16Array(bytes.buffer);
    const float32 = new Float32Array(pcm16.length);
    for (let i = 0; i < pcm16.length; i++) {
      float32[i] = pcm16[i] / 32768.0;
    }
    return float32;
  } catch (error) {
    console.error('Error decoding/converting Base64 PCM16 audio:', error);
    return null;
  }
}

async function playAudio(base64Audio, sampleRate = 24000) {
  const generation = playbackGeneration;
  cancelIdleAudioSuspend();
  if (!(await ensureAudioContextResumed())) {
    console.error('Cannot play audio: AudioContext not running');
    return false;
  }

  if (generation !== playbackGeneration) return false;
  if (!playbackWorkletNode) {
    console.error('Cannot play audio: Playback worklet node not initialized');
    return false;
  }

  const float32Audio = pcm16Base64ToFloat32(base64Audio);
  if (!float32Audio) {
    console.error('Failed to decode audio data');
    return false;
  }

  try {
    playbackWorkletNode.port.postMessage({ audioData: float32Audio.buffer }, [float32Audio.buffer]);
    scheduleIdleAudioSuspend(5000);
    return true;
  } catch (error) {
    console.error('Error sending audio data to PlaybackProcessor:', error);
    return false;
  }
}

async function stopAudioPlayback() {
  playbackGeneration++;

  if (!audioContext || !playbackWorkletNode) {
    return;
  }

  try {
    // Port messages are ordered. Keep the node connected for the next chunk.
    playbackWorkletNode.port.postMessage({ command: 'clear' });
  } catch (error) {
    console.error('Error stopping playback:', error);
  } finally {
    scheduleIdleAudioSuspend(200);
  }
}

function setOnError(callback) {
  onErrorCallback = callback;
}

function setOnRecordingState(callback) {
  onRecordingStateCallback = callback;
}

function cleanupAudio() {
  console.log('Cleaning up audio resources');
  stopRecording();
  stopAudioPlayback();

  disconnectPlayback();
  if (audioContext && audioContext.state !== 'closed') {
    audioContext.close();
    audioContext = null;
  }
  audioInitialized = false;
}

// Attach to window for global access
window.initAudioWithUserInteraction = initAudioWithUserInteraction;
window.requestMicrophonePermissionAndGetDevices = requestMicrophonePermissionAndGetDevices;
window.getAvailableMicrophones = getAvailableMicrophones;
window.startRecording = startRecording;
window.stopRecording = stopRecording;
window.playAudio = playAudio;
window.stopAudioPlayback = stopAudioPlayback;
window.cleanupAudio = cleanupAudio;
window.setOnError = setOnError;
window.setOnRecordingState = setOnRecordingState;

// Cleanup on page unload
window.addEventListener('beforeunload', cleanupAudio);
