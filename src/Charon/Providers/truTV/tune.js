(function () {
  try {
    const blockHeavyCodecs = (mimeType) => {
      if (typeof mimeType !== 'string') return false;
      return mimeType.toLowerCase().includes('av01');
    };
    if (window.MediaSource && !window.__charonCodecLocked) {
      window.__charonCodecLocked = true;
      const origIsTypeSupported = window.MediaSource.isTypeSupported.bind(window.MediaSource);
      window.MediaSource.isTypeSupported = function (mimeType) {
        if (blockHeavyCodecs(mimeType)) return false;
        return origIsTypeSupported(mimeType);
      };
    }
    if (window.HTMLMediaElement && !window.__charonCanPlayLocked) {
      window.__charonCanPlayLocked = true;
      const origCanPlayType = window.HTMLMediaElement.prototype.canPlayType;
      window.HTMLMediaElement.prototype.canPlayType = function (mimeType) {
        if (blockHeavyCodecs(mimeType)) return '';
        return origCanPlayType.call(this, mimeType);
      };
    }
    if (navigator.userActivation) {
      Object.defineProperty(navigator.userActivation, 'isActive', { get: () => true });
      Object.defineProperty(navigator.userActivation, 'hasBeenActive', { get: () => true });
    }
  } catch {}

  const findMainVideo = () =>
    document.querySelector('video.top-player-video-element') ||
    Array.from(document.querySelectorAll('video'))
      .sort((a, b) => (b.videoWidth * b.videoHeight) - (a.videoWidth * a.videoHeight))[0];

  const clickPlayIfNeeded = (v) => {
    const now = Date.now();
    if (now - (window.__charonTurnerPlayAt || 0) < 1500) return;

    const slateBtn = document.querySelector('.tui-start-slate, .tui-play-slate');
    const playBtn = document.querySelector('.tui-play[role="button"], [aria-label="Play"][role="button"]');

    if (slateBtn && getComputedStyle(slateBtn.parentElement || slateBtn).display !== 'none') {
      window.__charonTurnerPlayAt = now;
      slateBtn.click();
    } else if (playBtn) {
      window.__charonTurnerPlayAt = now;
      playBtn.click();
    }

    if (v) v.play().catch(() => {});
  };

  window.__charonIsPaused = () => {
    const v = findMainVideo();
    if (!v) return false;
    return v.paused;
  };

  const checkPlayer = () => {
    const v = findMainVideo();
    if (!v) return;

    if (v.paused || v.readyState < 2) {
      clickPlayIfNeeded(v);
    }

    if (!v.paused && (v.muted || v.volume === 0)) {
      const muteBtn = document.querySelector('.tui-volume__button[aria-label*="Unmute" i], [aria-label*="Unmute" i]');
      if (muteBtn) muteBtn.click();
      v.muted = false;
      v.volume = 1.0;
    } else if (!v.paused && v.volume < 1.0) {
      v.volume = 1.0;
    }

    // Jump to live edge once playing if a Seek to Live button is present
    if (!v.paused && !window.__charonTurnerLiveClicked) {
      const liveBtn = document.querySelector('[aria-label="Seek to Live"], .tui-live-button');
      if (liveBtn && getComputedStyle(liveBtn).display !== 'none') {
        window.__charonTurnerLiveClicked = true;
        liveBtn.click();
      }
    }

    if (!v.__charonStyled && !v.paused && v.readyState >= 2 && v.videoWidth > 0) {
      v.__charonStyled = true;
      v.style.cssText = [
        'background: black !important',
        'cursor: none !important',
        'display: block !important',
        'height: 100vh !important',
        'width: 100vw !important',
        'left: 0 !important',
        'top: 0 !important',
        'margin: 0 !important',
        'max-height: none !important',
        'max-width: none !important',
        'object-fit: fill !important',
        'position: fixed !important',
        'z-index: 2147483647 !important'
      ].join('; ');
    }
  };

  checkPlayer();
  if (window.__charonTunerActive) return;
  window.__charonTunerActive = true;
  setInterval(checkPlayer, 300);
})();