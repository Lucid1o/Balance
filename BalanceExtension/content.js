// Balance Content Script — controls <video>/<audio> volume smoothly per tab.
// Everything stays strictly on localhost. Restores original volumes if Balance stops responding.

(() => {
  if (window.__balanceHooked) return;
  window.__balanceHooked = true;

  const mediaState = new WeakMap();
  const trackedElements = new Set();
  let targetMultiplier = 1.0;
  let currentMultiplier = 1.0;
  let fadeStart = 0;
  let fadeFrom = 1.0;
  let fadeDuration = 200;
  let fadeRaf = null;
  let lastCommandTime = Date.now();
  let micActive = false;

  // Detect browser-tab microphone use best-effort (calls inside Chrome/Edge).
  try {
    if (navigator.mediaDevices && typeof navigator.mediaDevices.getUserMedia === "function") {
      const origGetUserMedia = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
      navigator.mediaDevices.getUserMedia = async function (constraints) {
        const stream = await origGetUserMedia(constraints);
        if (constraints && constraints.audio && stream && stream.getAudioTracks) {
          const tracks = stream.getAudioTracks();
          if (tracks.length > 0) {
            micActive = true;
            for (const track of tracks) {
              track.addEventListener("ended", () => {
                micActive = false;
              }, { once: true });
            }
          }
        }
        return stream;
      };
    }
  } catch {
    // Ignore restricted frame errors.
  }

  function registerMedia(el) {
    if (!el || trackedElements.has(el)) return;
    trackedElements.add(el);

    const state = {
      baseVolume: typeof el.volume === "number" ? el.volume : 1.0,
      lastApplied: typeof el.volume === "number" ? el.volume : 1.0,
      ignoringEvent: false
    };
    mediaState.set(el, state);

    el.addEventListener("volumechange", () => {
      if (state.ignoringEvent) return;
      if (Math.abs(el.volume - state.lastApplied) < 0.005) return;

      // User (or site) manually changed the player's own volume slider.
      if (currentMultiplier > 0.05) {
        state.baseVolume = Math.max(0, Math.min(1, el.volume / currentMultiplier));
      } else {
        state.baseVolume = Math.max(0, Math.min(1, el.volume));
      }
      state.lastApplied = el.volume;
    }, true);

    applyToElement(el, currentMultiplier);
  }

  function scanMedia() {
    try {
      const nodes = document.querySelectorAll("video, audio");
      for (const el of nodes) {
        registerMedia(el);
      }
    } catch {
      // Ignore DOM access errors.
    }
  }

  function applyToElement(el, mult) {
    const state = mediaState.get(el);
    if (!state) return;

    const desired = Math.max(0, Math.min(1, state.baseVolume * mult));
    if (Math.abs(el.volume - desired) < 0.002) return;

    try {
      state.ignoringEvent = true;
      el.volume = desired;
      state.lastApplied = desired;
    } catch {
      // Read-only or restricted element.
    } finally {
      setTimeout(() => {
        state.ignoringEvent = false;
      }, 0);
    }
  }

  function stepFade(now) {
    const t = fadeDuration > 0 ? Math.min(1, (now - fadeStart) / fadeDuration) : 1;
    const eased = targetMultiplier < fadeFrom
      ? 1 - Math.pow(1 - t, 3) // ease-out down (200 ms)
      : (t < 0.5 ? 4 * t * t * t : 1 - Math.pow(-2 * t + 2, 3) / 2); // ease-in-out up (1 s)

    currentMultiplier = fadeFrom + (targetMultiplier - fadeFrom) * eased;

    for (const el of trackedElements) {
      if (!el.isConnected && !el.paused) {
        continue;
      }
      if (!el.isConnected) {
        trackedElements.delete(el);
        continue;
      }
      applyToElement(el, currentMultiplier);
    }

    if (t < 1) {
      fadeRaf = requestAnimationFrame(stepFade);
    } else {
      currentMultiplier = targetMultiplier;
      fadeRaf = null;
    }
  }

  function setTargetMultiplier(mult) {
    lastCommandTime = Date.now();
    const clamped = Math.max(0, Math.min(1, Number(mult)));
    if (Math.abs(clamped - targetMultiplier) < 0.004) return;

    fadeFrom = currentMultiplier;
    targetMultiplier = clamped;
    fadeDuration = clamped < currentMultiplier ? 200 : 1000;
    fadeStart = performance.now();

    if (fadeRaf !== null) cancelAnimationFrame(fadeRaf);
    fadeRaf = requestAnimationFrame(stepFade);
  }

  function detectPageKindAndSpeech(hasVideo, hasAudioOnly) {
    let pageKindHint = "";
    let pageGenre = "";
    let hasCaptionsSpeech = false;

    try {
      const host = (location.hostname || "").toLowerCase();
      // Dedicated music streaming hostnames
      if (
        host === "music.youtube.com" ||
        host.includes("open.spotify.") ||
        host.includes("music.apple.") ||
        host.includes("soundcloud.") ||
        host.includes("tidal.") ||
        host.includes("deezer.") ||
        host.includes("music.amazon.") ||
        host.includes("bandcamp.") ||
        host.includes("pandora.")
      ) {
        pageKindHint = "music";
      }

      // YouTube watch page genre metadata ("Music" vs "Education", "Gaming", etc.)
      const genreEl = document.querySelector('meta[itemprop="genre"]');
      if (genreEl && genreEl.content) {
        pageGenre = String(genreEl.content).trim();
        const gLow = pageGenre.toLowerCase();
        if (gLow === "music") {
          pageKindHint = "music";
        } else if (hasVideo && gLow.length > 0) {
          pageKindHint = "video";
        }
      }

      // Audio-only player on page with no video -> Music hint
      if (!pageKindHint && hasAudioOnly && !hasVideo) {
        pageKindHint = "music";
      } else if (!pageKindHint && hasVideo) {
        pageKindHint = "video";
      }

      // Active visible captions/subtitles on YouTube or HTML5 textTracks -> live speech cue
      const ytCap = document.querySelector(".ytp-caption-segment");
      if (ytCap && ytCap.textContent && ytCap.textContent.trim().length > 0) {
        hasCaptionsSpeech = true;
      } else {
        for (const el of trackedElements) {
          if (el.tagName === "VIDEO" && el.textTracks) {
            for (const track of el.textTracks) {
              if (track.mode === "showing" && track.activeCues && track.activeCues.length > 0) {
                hasCaptionsSpeech = true;
                break;
              }
            }
          }
          if (hasCaptionsSpeech) break;
        }
      }
    } catch {
      // Ignore DOM inspection errors.
    }

    return { pageKindHint, pageGenre, hasCaptionsSpeech };
  }

  function getMediaStatus() {
    scanMedia();
    let playing = false;
    let hasVideo = false;
    let hasAudioOnly = false;
    let level = 0;

    for (const el of trackedElements) {
      if (!el.isConnected) {
        trackedElements.delete(el);
        continue;
      }
      const isPlaying = !el.paused && !el.ended && el.readyState >= 2 && !el.muted;
      if (isPlaying) {
        playing = true;
        if (el.tagName === "VIDEO") hasVideo = true;
        else hasAudioOnly = true;
        const st = mediaState.get(el);
        const vol = st ? st.baseVolume : el.volume;
        if (vol > level) level = vol;
      }
    }

    const hints = detectPageKindAndSpeech(hasVideo, hasAudioOnly);

    return {
      ok: true,
      hasElements: trackedElements.size > 0,
      mediaPlaying: playing,
      hasVideo,
      pageKindHint: hints.pageKindHint,
      pageGenre: hints.pageGenre,
      hasCaptionsSpeech: hints.hasCaptionsSpeech,
      micActive,
      level: playing ? Math.max(0.15, level) : 0,
      controllable: trackedElements.size > 0 || !playing
    };
  }

  // Watch for dynamically created players (YouTube SPA, Twitch, etc.).
  const startObserver = () => {
    scanMedia();
    try {
      const obs = new MutationObserver(() => scanMedia());
      obs.observe(document.documentElement, { childList: true, subtree: true });
    } catch {
      // Ignore.
    }
  };

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", startObserver, { once: true });
  } else {
    startObserver();
  }

  // Safety auto-restore if Balance exits or stops sending heartbeats (> 3 s).
  setInterval(() => {
    if (currentMultiplier < 0.99 && Date.now() - lastCommandTime > 3000) {
      setTargetMultiplier(1.0);
    }
    scanMedia();
  }, 800);

  chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
    if (!msg) return;
    if (msg.type === "balance_set_volume") {
      setTargetMultiplier(msg.multiplier);
      sendResponse(getMediaStatus());
    } else if (msg.type === "balance_probe") {
      sendResponse(getMediaStatus());
    }
  });
})();
