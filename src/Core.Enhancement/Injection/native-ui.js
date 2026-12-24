(() => {
  const version = '2.18.0';
  if (globalThis.__agyPowertools?.version === version && !globalThis.__agyPowertools?.booting) return;
  if (globalThis.__agyPowertools) {
    if (globalThis.__agyPowertools.booting) delete globalThis.__agyPowertools;
    else globalThis.__agyPowertools.dispose?.();
  }
  if (!document.head || !document.body || !globalThis.React?.createElement || !globalThis.ReactDOM?.createRoot) {
    if (!globalThis.__agyPowertoolsPending) {
      globalThis.__agyPowertoolsPending = true;
      const retry = () => { delete globalThis.__agyPowertoolsPending; initialize(); };
      if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', retry, { once: true });
      else setTimeout(retry, 150);
    }
    return;
  }
  initialize();

  function initialize() {
    if (globalThis.__agyPowertools && !globalThis.__agyPowertools.booting) return;
    if (!document.head || !document.body || !globalThis.React?.createElement || !globalThis.ReactDOM?.createRoot) return;
    if (globalThis.__agyPowertools?.booting) delete globalThis.__agyPowertools;
    const R = globalThis.React;
    const h = R.createElement;
    const adapter = globalThis.__agyNativeAdapter;
    if (!adapter) return;

    const roots = new Map(), pending = new Map(), haloKeys = new WeakMap(), modelFlexAnchors = new WeakMap();
    let sequence = 0, state = null, lastId = '', busy = false, disposed = false;

    const defaults = {
      enabled: true,
      language: 'zh-CN',
      contextRing: true,
      speedStats: true,
      overviewQuota: true,
      composerWorkingBeam: true,
      composerWorkingBeamPalette: 'gemini',
      composerQuotaHaloWindow: 'auto',
      pricingMode: 'standard'
    };
    const normalizeRuntimeOptions = raw => {
      const src = raw && typeof raw === 'object' ? raw : {};
      return {
        ...defaults,
        enabled: typeof src.enabled === 'boolean' ? src.enabled : defaults.enabled,
        language: ['zh-CN', 'zh-TW', 'en'].includes(src.language) ? src.language : defaults.language,
        contextRing: typeof src.contextRing === 'boolean' ? src.contextRing : defaults.contextRing,
        speedStats: typeof src.speedStats === 'boolean' ? src.speedStats : defaults.speedStats,
        overviewQuota: typeof src.overviewQuota === 'boolean' ? src.overviewQuota : defaults.overviewQuota,
        composerWorkingBeam: typeof src.composerWorkingBeam === 'boolean' ? src.composerWorkingBeam : defaults.composerWorkingBeam,
        composerWorkingBeamPalette: typeof src.composerWorkingBeamPalette === 'string' && src.composerWorkingBeamPalette ? src.composerWorkingBeamPalette : defaults.composerWorkingBeamPalette,
        composerQuotaHaloWindow: typeof src.composerQuotaHaloWindow === 'string' && src.composerQuotaHaloWindow ? src.composerQuotaHaloWindow : defaults.composerQuotaHaloWindow,
        pricingMode: typeof src.pricingMode === 'string' && src.pricingMode ? src.pricingMode : defaults.pricingMode
      };
    };

    let options = normalizeRuntimeOptions(globalThis.__agyInitialSettings), settingsLoaded = false;
    const t = text => globalThis.__agyI18n?.t(text, options.language) || text;
    const toTw = value => options.language === 'zh-TW' && typeof globalThis.__agyToZhTw === 'function' ? globalThis.__agyToZhTw(value) : value;
    const uiText = (zh, en) => options.language === 'en' ? en : toTw(zh);
    const getLocalizer = () => globalThis.__agyLocalization;

    const listeners = new Set();
    let revision = 0, account = null, accountFetchedAt = 0, estimates = [], lastConversation = null;
    let lastAccountAt = 0, lastForceAccountAt = 0, lastAccountFailAt = 0, accountReqSeq = 0;
    const subscribe = listener => { listeners.add(listener); return () => listeners.delete(listener); };
    const useRevision = () => R.useSyncExternalStore ? R.useSyncExternalStore(subscribe, () => revision) : revision;
    const emit = () => { revision++; for (const listener of listeners) { try { listener(); } catch {} } };

    let renderError = '';
    const Boundary = R.Component ? class extends R.Component {
      constructor(props) { super(props); this.state = { failed: false }; }
      static getDerivedStateFromError() { return { failed: true }; }
      componentDidCatch(error) { renderError = error?.message || String(error); }
      render() { return this.state.failed ? null : this.props.children; }
    } : null;
    const wrapSafe = node => (Boundary && node != null ? h(Boundary, null, node) : node);

    const signalController = new AbortController();
    const densityStyle = document.createElement('style');
    densityStyle.dataset.agyDensityStyle = '';
    densityStyle.textContent = `
      @keyframes agy-soft-in{from{opacity:0;transform:translate3d(0,2px,0)}to{opacity:1;transform:translate3d(0,0,0)}}
      .agy-quota-halo-root{position:absolute;inset:0;pointer-events:none;z-index:2;border-radius:inherit}
      .agy-beam-canvas{position:absolute;inset:-6px;width:calc(100% + 12px);height:calc(100% + 12px);pointer-events:none;display:block;z-index:3}
      .agy-beam-fallback-svg{position:absolute;inset:-5px;width:calc(100% + 10px);height:calc(100% + 10px);pointer-events:none;overflow:visible;z-index:3;opacity:0;transition:opacity 420ms ease}
      .agy-beam-fallback-svg[data-active=true]{opacity:1}
      @keyframes agy-beam-dash{from{stroke-dashoffset:0}to{stroke-dashoffset:-100}}
      .agy-beam-fallback-arc{animation:agy-beam-dash 2.8s linear infinite}
      @keyframes agy-running-row-pulse{0%,100%{box-shadow:0 0 0 1px rgba(16,185,129,.42),0 1px 4px rgba(16,185,129,.10)}50%{box-shadow:0 0 0 1.5px rgba(16,185,129,.78),0 0 12px rgba(16,185,129,.22)}}
      [data-agy-running-conv="1"]{border-radius:10px!important;background:rgba(16,185,129,.10)!important;box-shadow:0 0 0 1px rgba(16,185,129,.42),0 1px 4px rgba(16,185,129,.10);animation:agy-running-row-pulse 2.2s ease-in-out infinite;transition:background 180ms ease,box-shadow 180ms ease}
      [data-agy-running-conv="1"]:hover{background:rgba(16,185,129,.16)!important}
      .dark [data-agy-running-conv="1"]{background:rgba(16,185,129,.15)!important;box-shadow:0 0 0 1px rgba(52,211,153,.46),0 1px 6px rgba(16,185,129,.16)}
      .dark [data-agy-running-conv="1"]:hover{background:rgba(16,185,129,.22)!important}
      [data-agy-running-conv="1"] a[href^="/c/"]{background:transparent!important;border-color:transparent!important;color:#047857!important;font-weight:600}
      .dark [data-agy-running-conv="1"] a[href^="/c/"]{color:#34d399!important}
      [data-agy-running-conv="1"] svg{color:#10b981!important}
      .dark [data-agy-running-conv="1"] svg{color:#34d399!important}
      a[href^="/c/"][data-agy-running-conv="1"]{color:#047857!important;font-weight:600}
      .dark a[href^="/c/"][data-agy-running-conv="1"]{color:#34d399!important}
      @media(prefers-reduced-motion:reduce){.agy-beam-fallback-arc,[data-agy-running-conv="1"]{animation:none}}
      [data-agy-powertools-root="ring"]{animation:agy-soft-in 140ms ease-out both}
      .agy-pt-btn{display:inline-flex;align-items:center;justify-content:center;gap:4px;height:26px;padding:0 7px;border-radius:6px;border:none;background:transparent;color:var(--muted-foreground,inherit);font:inherit;font-size:12.5px;line-height:1;cursor:pointer;user-select:none;white-space:nowrap;flex-shrink:0;transition:background-color 140ms ease,color 140ms ease}
      .agy-pt-btn[data-size="icon"]{width:26px;padding:0;gap:0}
      .agy-pt-btn:hover,.agy-pt-btn[aria-expanded="true"]{background:color-mix(in srgb,var(--foreground,currentColor) 8%,transparent);color:var(--foreground,inherit)}
      .agy-pt-btn:focus-visible{outline:1.5px solid var(--primary,#3b82f6);outline-offset:1px}
      .agy-pt-popover{position:fixed;top:0;left:0;z-index:99990;max-width:calc(100vw - 20px);max-height:min(80vh,520px);overflow-y:auto;padding:8px;border-radius:12px;border:1px solid color-mix(in srgb,var(--foreground,currentColor) 12%,var(--border,rgba(128,128,128,.25)));background:var(--popover,var(--card,#ffffff));color:var(--popover-foreground,var(--foreground,inherit));box-shadow:0 12px 32px rgba(0,0,0,.18),0 2px 8px rgba(0,0,0,.08);animation:agy-soft-in 120ms ease-out both;font-size:12px;line-height:1.45}
      .dark .agy-pt-popover{background:color-mix(in srgb,var(--popover,var(--card,#18181b)) 96%,var(--background,#09090b));border-color:color-mix(in srgb,var(--foreground,#ffffff) 14%,var(--border,rgba(255,255,255,.12)));box-shadow:0 16px 38px rgba(0,0,0,.48),0 2px 10px rgba(0,0,0,.28)}
      .agy-pt-collapsible-btn{display:flex;align-items:center;justify-content:space-between;width:100%;padding:5px 8px;margin-top:2px;border:none;border-radius:6px;background:transparent;color:var(--muted-foreground,inherit);font:inherit;font-size:12px;cursor:pointer;text-align:left;transition:background-color 140ms ease,color 140ms ease}
      .agy-pt-collapsible-btn:hover{background:color-mix(in srgb,var(--foreground,currentColor) 6%,transparent);color:var(--foreground,inherit)}
      .agy-pt-collapsible-arrow{display:inline-flex;align-items:center;justify-content:center;transition:transform 160ms ease}
      .agy-pt-collapsible-btn[aria-expanded="true"] .agy-pt-collapsible-arrow{transform:rotate(90deg)}
      .agy-composer-quota{display:inline-flex;align-items:center;gap:8px;margin-left:4px;padding:2px 8px;border-radius:999px;background:color-mix(in srgb,var(--secondary,rgba(128,128,128,.12)) 65%,transparent);border:1px solid color-mix(in srgb,var(--border,rgba(128,128,128,.2)) 80%,transparent);font-size:11px;line-height:1.2;color:var(--muted-foreground,inherit);user-select:none;cursor:pointer;white-space:nowrap;flex-shrink:0;transition:border-color 140ms ease,background-color 140ms ease}
      .agy-composer-quota:hover{border-color:color-mix(in srgb,var(--foreground,currentColor) 26%,transparent);background:color-mix(in srgb,var(--secondary,rgba(128,128,128,.18)) 95%,transparent)}
      .agy-cq-item{display:inline-flex;align-items:center;gap:5px;font-variant-numeric:tabular-nums}
      .agy-cq-label{font-size:10.5px;font-weight:600;color:var(--muted-foreground,inherit)}
      .agy-cq-track{display:inline-flex;align-items:stretch;width:40px;height:5px;border-radius:999px;background:color-mix(in srgb,var(--muted-foreground,#94a3b8) 26%,transparent);overflow:hidden;flex-shrink:0}
      .agy-cq-fill{display:block;height:100%;border-radius:999px;transition:width 240ms ease}
      .agy-cq-pct{font-size:10.5px;font-weight:700}
      .agy-cq-sep{width:1px;height:10px;background:color-mix(in srgb,var(--border,rgba(128,128,128,.35)) 90%,transparent);flex-shrink:0}
      .agy-composer-footer:has([data-agy-powertools-root="ring"]) > :first-child{overflow:hidden}
      @container input-footer (max-width: 500px){
        [data-testid="agy-speed-stats-trigger"]{width:28px;min-width:28px;padding-inline:0;gap:0;justify-content:center}
        [data-testid="agy-speed-stats-trigger"] .agy-composer-label{display:none}
      }
      @container input-footer (max-width: 400px){
        [data-testid="agy-context-ring-trigger"]{width:28px;min-width:28px;padding-inline:0;gap:0;justify-content:center}
        [data-testid="agy-context-ring-trigger"] .agy-composer-label{display:none}
      }
      @container input-footer (max-width: 240px){
        [data-testid="agy-speed-stats-trigger"]{display:none}
      }
      .pt-tip-pop{position:fixed;top:0;left:0;z-index:99999;width:max-content;max-width:min(360px,calc(100vw - 20px));max-height:min(240px,calc(100vh - 20px));padding:7px 10px;border-radius:8px;border:1px solid color-mix(in srgb,var(--foreground) 10%,var(--border));background:var(--card);color:var(--foreground);font-size:12px;line-height:1.45;font-weight:400;white-space:pre-line;overflow:hidden;overflow-wrap:anywhere;word-break:break-word;pointer-events:none;opacity:0;transform:translate3d(0,2px,0) scale(.985);transition:opacity 110ms ease,transform 110ms cubic-bezier(.16,1,.3,1);box-shadow:0 8px 22px rgba(0,0,0,.12),0 2px 6px rgba(0,0,0,.06)}
      .dark .pt-tip-pop{background:color-mix(in srgb,var(--card) 92%,var(--background));border-color:color-mix(in srgb,var(--foreground) 14%,var(--border));box-shadow:0 12px 30px rgba(0,0,0,.42),0 2px 8px rgba(0,0,0,.22)}
      .pt-tip-pop[data-open=true]{opacity:1;transform:translate3d(0,0,0) scale(1)}
      .pt-tip-pop[data-mono=true]{font-family:var(--font-mono,ui-monospace,SFMono-Regular,Menlo,monospace);font-size:11px;line-height:1.45}
      .pt-tip-pop-body{display:-webkit-box;-webkit-line-clamp:10;-webkit-box-orient:vertical;overflow:hidden;overflow-wrap:anywhere}
      @media(prefers-reduced-motion:reduce){.pt-tip-pop,.agy-pt-popover{transition:none;animation:none}}
    `;
    document.head.append(densityStyle);

    function installThemeTooltips(doc, signal) {
      if (!doc || typeof doc.addEventListener !== 'function') return;
      let pop = null, body = null, activeTarget = null, showTimer = 0, lastHideAt = 0, describedTarget = null;
      const TIP_ID = 'agy-pt-tip-pop';
      const ensurePop = () => {
        if (pop && pop.isConnected) return pop;
        if (!doc.body || typeof doc.createElement !== 'function') return null;
        pop = doc.createElement('div');
        pop.id = TIP_ID;
        pop.className = 'pt-tip-pop';
        pop.setAttribute('role', 'tooltip');
        pop.setAttribute('aria-hidden', 'true');
        pop.dataset.open = 'false';
        body = doc.createElement('div');
        body.className = 'pt-tip-pop-body';
        pop.append(body);
        doc.body.append(pop);
        return pop;
      };
      const clearTimer = () => { if (showTimer) { clearTimeout(showTimer); showTimer = 0; } };
      const detachAria = () => {
        if (!describedTarget) return;
        try {
          if (describedTarget.getAttribute?.('aria-describedby') === TIP_ID) describedTarget.removeAttribute?.('aria-describedby');
        } catch {}
        describedTarget = null;
      };
      const hide = (recordWarm = true) => {
        clearTimer();
        detachAria();
        const wasOpen = pop?.dataset?.open === 'true';
        if (wasOpen && recordWarm) lastHideAt = Date.now();
        if (pop) {
          pop.dataset.open = 'false';
          pop.setAttribute('aria-hidden', 'true');
        }
        activeTarget = null;
      };
      const position = target => {
        if (!pop || !target || typeof target.getBoundingClientRect !== 'function') return;
        const rect = target.getBoundingClientRect();
        if (!rect || (!rect.width && !rect.height)) return;
        const vw = Math.max(240, Number(globalThis.innerWidth) || doc.documentElement?.clientWidth || 1280);
        const vh = Math.max(180, Number(globalThis.innerHeight) || doc.documentElement?.clientHeight || 800);
        if (pop.style) { pop.style.left = '0px'; pop.style.top = '0px'; }
        const pr = typeof pop.getBoundingClientRect === 'function' ? pop.getBoundingClientRect() : null;
        const pw = Math.max(24, pr?.width || pop.offsetWidth || 180);
        const ph = Math.max(20, pr?.height || pop.offsetHeight || 28);
        const gap = 8, pad = 10;
        const pref = target.getAttribute?.('data-pt-tip-place') || 'top';
        let left = rect.left + (rect.width - pw) / 2;
        let top = rect.top - ph - gap;
        if (pref === 'right') {
          left = rect.right + gap;
          top = rect.top + (rect.height - ph) / 2;
          if (left + pw > vw - pad && rect.left - pw - gap >= pad) left = rect.left - pw - gap;
        } else if (pref === 'left') {
          left = rect.left - pw - gap;
          top = rect.top + (rect.height - ph) / 2;
          if (left < pad && rect.right + pw + gap <= vw - pad) left = rect.right + gap;
        } else if (pref === 'bottom') {
          top = rect.bottom + gap;
          if (top + ph > vh - pad && rect.top - ph - gap >= pad) top = rect.top - ph - gap;
        } else {
          if (top < pad && rect.bottom + ph + gap <= vh - pad) top = rect.bottom + gap;
        }
        left = Math.max(pad, Math.min(vw - pw - pad, left));
        top = Math.max(pad, Math.min(vh - ph - pad, top));
        if (pop.style) {
          pop.style.left = `${Math.round(left)}px`;
          pop.style.top = `${Math.round(top)}px`;
        }
      };
      const showNow = target => {
        if (!target || target.isConnected === false) { hide(false); return; }
        const textVal = String(target.getAttribute?.('data-pt-tip') || '').trim();
        if (!textVal) { hide(false); return; }
        const el = ensurePop();
        if (!el || !body) return;
        body.textContent = textVal;
        if (target.getAttribute?.('data-pt-tip-mono') === 'true') el.dataset.mono = 'true';
        else delete el.dataset.mono;
        el.setAttribute('aria-hidden', 'false');
        position(target);
        el.dataset.open = 'true';
        detachAria();
        if (!target.getAttribute?.('aria-describedby')) {
          try { target.setAttribute?.('aria-describedby', TIP_ID); describedTarget = target; } catch {}
        }
      };
      const scheduleShow = (target, immediate = false) => {
        if (!target) return;
        const textVal = String(target.getAttribute?.('data-pt-tip') || '').trim();
        if (!textVal) { if (activeTarget === target) hide(false); return; }
        clearTimer();
        activeTarget = target;
        const warm = pop?.dataset?.open === 'true' || (Date.now() - lastHideAt) < 360;
        if (immediate || warm) { showNow(target); return; }
        showTimer = setTimeout(() => { showTimer = 0; if (activeTarget === target) showNow(target); }, 180);
      };
      const findHost = node => {
        const el = node && typeof node.closest === 'function' ? node : node?.parentElement;
        if (!el || typeof el.closest !== 'function') return null;
        const host = el.closest('[data-pt-tip]');
        return host && String(host.getAttribute?.('data-pt-tip') || '').trim() ? host : null;
      };
      doc.addEventListener('pointerover', e => {
        const host = findHost(e?.target);
        if (!host) { if (activeTarget) hide(true); return; }
        if (host === activeTarget && (pop?.dataset?.open === 'true' || showTimer)) return;
        scheduleShow(host, false);
      }, { signal, capture: true });
      doc.addEventListener('pointerout', e => {
        if (!activeTarget) return;
        const nextHost = findHost(e?.relatedTarget);
        if (nextHost === activeTarget) return;
        if (nextHost) { scheduleShow(nextHost, true); return; }
        hide(true);
      }, { signal, capture: true });
      doc.addEventListener('focusin', e => {
        const host = findHost(e?.target);
        if (!host) return;
        scheduleShow(host, true);
      }, { signal, capture: true });
      doc.addEventListener('focusout', e => {
        if (!activeTarget) return;
        const nextHost = findHost(e?.relatedTarget);
        if (nextHost && nextHost !== activeTarget) { scheduleShow(nextHost, true); return; }
        hide(false);
      }, { signal, capture: true });
      doc.addEventListener('pointerdown', () => hide(false), { signal, capture: true });
      doc.addEventListener('scroll', () => { if (activeTarget) hide(false); }, { signal, capture: true, passive: true });
      doc.addEventListener('keydown', e => { if (e?.key === 'Escape' && activeTarget) hide(false); }, { signal, capture: true });
      if (typeof globalThis.addEventListener === 'function') {
        globalThis.addEventListener('blur', () => hide(false), { signal });
        globalThis.addEventListener('resize', () => { if (activeTarget && pop?.dataset?.open === 'true') position(activeTarget); }, { signal });
      }
      signal?.addEventListener?.('abort', () => {
        hide(false);
        pop?.remove?.();
        pop = null;
        body = null;
      }, { once: true });
    }
    installThemeTooltips(document, signalController.signal);

    // 自有纯原生 React UI 原语：完全不依赖 Antigravity 内部混淆组件（HC/IC/JC/Uy/k0）
    const TriggerButtonImpl = (props, ref) => {
      const { size = 'sm', className = '', children, ...rest } = props;
      return h('button', {
        ...rest,
        ref,
        type: 'button',
        'data-size': size,
        className: className ? `agy-pt-btn ${className}` : 'agy-pt-btn'
      }, children);
    };
    const AgyTriggerButton = typeof R.forwardRef === 'function' ? R.forwardRef(TriggerButtonImpl) : TriggerButtonImpl;

    function AgyPopover({ trigger, width = 320, testId, ariaLabel, children }) {
      const [open, setOpen] = R.useState(false);
      const [pos, setPos] = R.useState(null);
      const triggerRef = R.useRef(null);
      const popRef = R.useRef(null);
      const useIsoEffect = R.useLayoutEffect || R.useEffect;

      const updatePosition = R.useCallback(() => {
        const anchor = triggerRef.current;
        const panel = popRef.current;
        if (!anchor || !panel || typeof anchor.getBoundingClientRect !== 'function') return;
        const rect = anchor.getBoundingClientRect();
        if (!rect || (!rect.width && !rect.height)) return;
        const vw = Math.max(260, Number(globalThis.innerWidth) || document.documentElement?.clientWidth || 1280);
        const vh = Math.max(200, Number(globalThis.innerHeight) || document.documentElement?.clientHeight || 800);
        const pr = typeof panel.getBoundingClientRect === 'function' ? panel.getBoundingClientRect() : null;
        const pw = Math.min(vw - 20, Math.max(180, pr?.width || panel.offsetWidth || width));
        const ph = Math.max(48, pr?.height || panel.offsetHeight || 220);
        const gap = 8, pad = 10;
        let left = rect.right - pw;
        let top = rect.top - ph - gap;
        if (top < pad && rect.bottom + ph + gap <= vh - pad) {
          top = rect.bottom + gap;
        }
        left = Math.max(pad, Math.min(vw - pw - pad, left));
        top = Math.max(pad, Math.min(vh - ph - pad, top));
        setPos(prev => (prev && prev.left === Math.round(left) && prev.top === Math.round(top))
          ? prev
          : { left: Math.round(left), top: Math.round(top) });
      }, [width]);

      useIsoEffect(() => {
        if (!open) { setPos(null); return; }
        updatePosition();
        const raf = typeof requestAnimationFrame === 'function' ? requestAnimationFrame(updatePosition) : 0;
        return () => { if (raf && typeof cancelAnimationFrame === 'function') cancelAnimationFrame(raf); };
      }, [open, updatePosition]);

      R.useEffect(() => {
        if (!open) return;
        const onPointerDown = e => {
          const target = e?.target;
          if (popRef.current?.contains?.(target) || triggerRef.current?.contains?.(target)) return;
          setOpen(false);
        };
        const onKeyDown = e => { if (e?.key === 'Escape') setOpen(false); };
        const onResize = () => updatePosition();
        const onScroll = e => {
          if (popRef.current?.contains?.(e?.target)) return;
          updatePosition();
        };
        document.addEventListener('pointerdown', onPointerDown, true);
        document.addEventListener('keydown', onKeyDown, true);
        document.addEventListener('scroll', onScroll, { capture: true, passive: true });
        globalThis.addEventListener?.('resize', onResize);
        return () => {
          document.removeEventListener('pointerdown', onPointerDown, true);
          document.removeEventListener('keydown', onKeyDown, true);
          document.removeEventListener('scroll', onScroll, true);
          globalThis.removeEventListener?.('resize', onResize);
        };
      }, [open, updatePosition]);

      const triggerNode = R.cloneElement(trigger, {
        ref: triggerRef,
        'aria-expanded': open ? 'true' : 'false',
        'aria-haspopup': 'dialog',
        onClick: e => {
          e.stopPropagation();
          trigger.props?.onClick?.(e);
          setOpen(v => !v);
        }
      });

      const portal = open && document.body && typeof globalThis.ReactDOM?.createPortal === 'function'
        ? globalThis.ReactDOM.createPortal(
            h('div', {
              ref: popRef,
              'data-agy-powertools-root': 'popover',
              'data-testid': testId,
              role: 'dialog',
              'aria-label': ariaLabel,
              className: 'agy-pt-popover',
              style: {
                width,
                left: pos ? `${pos.left}px` : '-9999px',
                top: pos ? `${pos.top}px` : '-9999px',
                visibility: pos ? 'visible' : 'hidden'
              },
              onClick: e => e.stopPropagation()
            }, wrapSafe(children)),
            document.body
          )
        : null;

      return h(R.Fragment, null, triggerNode, portal);
    }

    function AgyCollapsible({ trigger, defaultExpanded = false, children }) {
      const [expanded, setExpanded] = R.useState(Boolean(defaultExpanded));
      return h('div', { className: 'flex flex-col' },
        h('button', {
          type: 'button',
          className: 'agy-pt-collapsible-btn',
          'aria-expanded': expanded ? 'true' : 'false',
          onClick: () => setExpanded(v => !v)
        },
          h('span', null, trigger),
          h('span', { className: 'agy-pt-collapsible-arrow', 'aria-hidden': true },
            h('svg', { width: 12, height: 12, viewBox: '0 0 12 12', fill: 'none', stroke: 'currentColor', strokeWidth: 1.6, strokeLinecap: 'round', strokeLinejoin: 'round' },
              h('path', { d: 'M4.5 2.5 L8 6 L4.5 9.5' })))),
        expanded ? h('div', { className: 'flex flex-col pt-0.5' }, children) : null);
    }

    const request = (method, payload) => new Promise((resolve, reject) => {
      if (typeof globalThis.__agyPowertoolsHost !== 'function') {
        reject(new Error(t('连接中断')));
        return;
      }
      const id = ++sequence;
      const timer = setTimeout(() => { pending.delete(id); reject(new Error(t('连接中断'))); }, 10000);
      pending.set(id, { resolve, reject, timer });
      try {
        globalThis.__agyPowertoolsHost(JSON.stringify({ id, method, ...payload }));
      } catch (err) {
        clearTimeout(timer);
        pending.delete(id);
        reject(err);
      }
    });
    globalThis.__agyPowertoolsReceive = (id, reply) => {
      const entry = pending.get(id); if (!entry) return;
      clearTimeout(entry.timer); pending.delete(id);
      reply?.error ? entry.reject(new Error(reply.error)) : entry.resolve(reply);
    };

    const isExecActive = ex => Boolean(ex && (ex.status === 2 || ex.status === 4 || (ex.status === 1 && ex.terminationReason !== 2 && ![1, 3, 6, 11].includes(ex.terminationReason) && (ex.notFullyIdle || ex.activeSubagents?.length))));
    const isTurnRunning = () => isExecActive(adapter.executionState?.(currentId())) || ((adapter.runningConversationIds?.()?.length || 0) > 0);

    let loadingAccount = null;
    const ACCOUNT_POLL_MS = 60000;
    const ACCOUNT_FORCE_POLL_MS = 150000;
    const ACCOUNT_FAIL_BACKOFF_MS = 10000;
    const TURN_FINISH_FORCE_MIN_GAP_MS = 15000;
    const toResetMs = ts => ts && ts.seconds != null ? Number(ts.seconds) * 1000 + Math.floor((Number(ts.nanos) || 0) / 1e6) : null;

    function serializeQuotaGroups(rawGroups) {
      return (Array.isArray(rawGroups) ? rawGroups : [])
        .filter(g => g && typeof g === 'object')
        .map(g => ({
          displayName: typeof g.displayName === 'string' ? g.displayName : '',
          buckets: (Array.isArray(g.buckets) ? g.buckets : [])
            .filter(b => b && b.disabled !== true)
            .map(b => {
              const rawFrac = b.remaining?.case === 'remainingFraction' ? b.remaining.value : b.remainingFraction;
              const remainingFraction = typeof rawFrac === 'number' && Number.isFinite(rawFrac)
                ? Math.max(0, Math.min(1, rawFrac))
                : null;
              const rawResetMs = toResetMs(b.resetTime) ?? (Number.isFinite(b.resetTimeMs) ? b.resetTimeMs : null);
              const resetTimeMs = (remainingFraction != null && remainingFraction >= 1 && b.description === '') ? null : rawResetMs;
              return {
                bucketId: String(b.bucketId || ''),
                window: b.window === 'weekly' || /weekly/i.test(b.bucketId || '') ? 'weekly' : '5h',
                remainingFraction,
                resetTimeMs
              };
            })
        }));
    }

    function refreshAccount(force = false) {
      if (typeof adapter.retrieveUserQuotaSummary !== 'function' && typeof adapter.service !== 'function') {
        return Promise.resolve({ ok: false, skipped: true });
      }
      const isForce = Boolean(force);
      if (loadingAccount && !isForce) return loadingAccount;
      const seq = ++accountReqSeq;
      const reqPromise = Promise.resolve()
        .then(() => typeof adapter.retrieveUserQuotaSummary === 'function'
          ? adapter.retrieveUserQuotaSummary({ forceRefresh: isForce })
          : adapter.service().retrieveUserQuotaSummary(isForce ? { forceRefresh: true } : {}))
        .then(async reply => {
          if (seq !== accountReqSeq || disposed) return { ok: false, stale: true };
          const fetchedAt = Date.now();
          account = reply?.response || null;
          accountFetchedAt = fetchedAt;
          lastAccountAt = fetchedAt;
          lastAccountFailAt = 0;
          if (isForce || !lastForceAccountAt) lastForceAccountAt = fetchedAt;
          emit();
          const cap = adapter.capabilities?.() || {};
          const groups = serializeQuotaGroups(account?.groups);
          const obsReply = await request('quota.observe', { groups, accountKey: cap.email || '' }).catch(() => null);
          if (seq !== accountReqSeq || disposed) return { ok: false, stale: true };
          if (obsReply?.estimates) {
            estimates = obsReply.estimates;
            emit();
          }
          return { ok: true, estimates };
        })
        .catch(err => {
          if (seq === accountReqSeq) lastAccountFailAt = Date.now();
          throw err;
        })
        .finally(() => {
          if (loadingAccount === reqPromise) loadingAccount = null;
        });
      loadingAccount = reqPromise;
      return reqPromise;
    }

    const currentId = () => location.pathname.match(/^\/c\/([a-zA-Z0-9_-]+)/)?.[1] || '';
    const stateCache = new Map();
    const rememberState = (id, value) => {
      if (!id || !value) return;
      stateCache.delete(id);
      stateCache.set(id, value);
      if (stateCache.size > 32) stateCache.delete(stateCache.keys().next().value);
    };
    const composerConversationId = (model, card) =>
      adapter.composerCascadeId?.(model) || adapter.composerCascadeId?.(card) || currentId();
    const stateForConversation = cid =>
      !cid ? null : (cid === currentId() ? (state?.conversationId === cid ? state : (stateCache.get(cid) || null)) : (stateCache.get(cid) || null));

    const prefetching = new Set();
    const prefetchConversation = id => {
      if (!id || disposed || !options.enabled || prefetching.has(id) || stateCache.has(id)) return;
      prefetching.add(id);
      void request('state', { conversationId: id, execution: adapter.executionState?.(id) })
        .then(reply => {
          rememberState(id, reply);
          if (id === currentId() && state?.conversationId !== id) {
            state = reply; lastConversation = reply;
          }
          mount(); emit();
        })
        .catch(() => {})
        .finally(() => prefetching.delete(id));
    };

    let mountedConversationId = '';
    const onLinkPointerDown = event => {
      const link = event.target?.closest?.('a[href^="/c/"]');
      if (!link || !options.enabled) return;
      const nextId = link.getAttribute('href')?.match(/^\/c\/([a-zA-Z0-9_-]+)/)?.[1];
      if (nextId) prefetchConversation(nextId);
    };
    document.addEventListener('pointerdown', onLinkPointerDown, { capture: true, signal: signalController.signal });

    const stopBeforeNavigate = adapter.router?.()?.subscribe?.('onBeforeNavigate', event => {
      const id = event?.toLocation?.pathname?.match(/^\/c\/([a-zA-Z0-9_-]+)/)?.[1];
      if (id) prefetchConversation(id);
    });
    const stopResolvedNavigation = adapter.router?.()?.subscribe?.('onResolved', () => {
      const id = currentId();
      if (id && stateCache.has(id)) { state = stateCache.get(id); lastId = id; }
      mount();
      void refresh();
    });

    const tokens = n => n == null ? '-' : n >= 1e6 ? `${(n / 1e6).toFixed(1)}M` : n >= 1000 ? `${(n / 1000).toFixed(1)}k` : String(n);
    const duration = ms => ms == null ? '-' : options.language === 'en'
      ? (ms >= 60000 ? `${Math.floor(ms / 60000)}m ${Math.floor(ms % 60000 / 1000)}s` : `${Math.max(0, Math.round(ms / 1000))}s`)
      : (ms >= 60000 ? `${Math.floor(ms / 60000)}分${Math.floor(ms % 60000 / 1000)}秒` : `${Math.max(0, Math.round(ms / 1000))}秒`);
    const moneyText = value => value == null ? '-' : `$${Number(value).toFixed(value !== 0 && value < 0.01 ? 4 : 2)}`;
    const row = (label, value, key) => h('div', { key, className: 'flex items-center justify-between gap-3 px-2 py-1 text-compact tabular-nums' },
      h('span', { className: 'text-muted-foreground' }, t(label)), h('span', { className: 'text-foreground whitespace-nowrap' }, value));
    const separator = key => h('div', { key, className: 'h-px bg-border my-2 -mx-1' });

    function CacheObservation({ data }) {
      const [now, setNow] = R.useState(Date.now);
      R.useEffect(() => { const timer = setInterval(() => setNow(Date.now()), 1000); return () => clearInterval(timer); }, []);
      const cache = globalThis.__agyDashboard?.cacheObservation?.(data?.requests, now);
      if (!cache) return null;
      const seconds = Math.ceil((cache.remainingMs || 0) / 1000);
      const value = cache.remainingMs > 0 ? `≈ ${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}` : uiText('待确认', 'Unconfirmed');
      const tip = uiText(`按最近请求开始时间计算的五分钟观察窗口，不代表服务端实际到期。最近请求缓存命中 ${cache.hitPercent}%。`, `Five-minute observation window from the last request start, not a server expiry. Last request cache hits: ${cache.hitPercent}%.`);
      return h('div', { 'data-pt-tip': tip, 'data-testid': 'agy-cache-observation', 'data-estimated': 'true' }, row(uiText('缓存观察', 'Cache window'), value, 'cache-window'));
    }

    const contextPalette = {
      'Chat Messages': '#2563eb',
      'System Prompt': '#ea580c',
      'Tools': '#0d9488',
      'MCP Tools': '#64748b',
      'MCP tools': '#64748b',
      'Skills': '#78716c',
      'Subagents': '#6366f1',
      'Plugins': '#8b5cf6',
      'Rules': '#94a3b8',
      'Memories': '#a1a1aa',
      'Memory files': '#a1a1aa',
      'Unspecified': '#9ca3af',
      '输入上下文': '#2563eb'
    };
    const fallbackSwatches = ['#64748b', '#78716c', '#94a3b8', '#a1a1aa'];
    const contextCategoryName = (raw, en) => {
      const map = en
        ? { 'Chat Messages': 'Messages', 'System Prompt': 'System prompt', 'Tools': 'System tools', 'MCP Tools': 'MCP tools', 'MCP tools': 'MCP tools', 'Skills': 'Skills', 'Subagents': 'Subagents', 'Plugins': 'Plugins', 'Rules': 'Rules', 'Memories': 'Memory files', 'Memory files': 'Memory files', 'Unspecified': 'Other', '输入上下文': 'Input context', '剩余空间': 'Free space' }
        : { 'Chat Messages': '消息', 'System Prompt': '系统提示', 'Tools': '系统工具', 'MCP Tools': 'MCP 工具', 'MCP tools': 'MCP 工具', 'Skills': '技能', 'Subagents': '子智能体', 'Plugins': '插件', 'Rules': '规则', 'Memories': '记忆文件', 'Memory files': '记忆文件', 'Unspecified': '其他开销', '输入上下文': '输入上下文', '剩余空间': '剩余空间' };
      const label = map[raw] || (en ? raw : t(raw));
      return en ? label : toTw(label);
    };
    const categoryRank = label => {
      if (label === 'Chat Messages' || label === '输入上下文') return 0;
      if (label === 'System Prompt') return 1;
      if (label === 'Tools') return 2;
      if (label === '剩余空间') return 99;
      return 10;
    };

    function Ring({ percent, size = 16 }) {
      return h('svg', { width: size, height: size, viewBox: '0 0 18 18', className: 'shrink-0 -rotate-90', 'aria-hidden': true },
        h('circle', { cx: 9, cy: 9, r: 6.5, fill: 'none', stroke: 'currentColor', strokeOpacity: 0.2, strokeWidth: 2 }),
        h('circle', {
          cx: 9, cy: 9, r: 6.5, fill: 'none', stroke: 'currentColor', strokeWidth: 2, strokeDasharray: 40.84,
          strokeDashoffset: 40.84 * (1 - Math.min(100, Math.max(0, percent || 0)) / 100)
        }));
    }

    function ContextDetails({ data }) {
      useRevision();
      const cw = data?.contextWindow || {}, en = options.language === 'en';
      const rawCategories = Array.isArray(cw.categories) ? cw.categories : [];
      const categories = [...rawCategories].sort((a, b) => {
        const ra = categoryRank(a.label), rb = categoryRank(b.label);
        if (ra !== rb) return ra - rb;
        return (b.tokens || 0) - (a.tokens || 0);
      });
      const colorFor = (c, idx) => c.key === 'free' ? 'var(--secondary)' : (contextPalette[c.label] || fallbackSwatches[idx % fallbackSwatches.length]);
      const usedHeadline = cw.usedPercent == null
        ? `${cw.compactedPending ? '≈' : ''}${tokens(cw.usedTokens)}`
        : uiText(`${cw.compactedPending ? '约已使用 ' : '已使用 '}${cw.usedPercent}%`, `${cw.compactedPending ? '~' : ''}${cw.usedPercent}% used`);
      const capacityRight = cw.maxTokens == null
        ? `${cw.compactedPending ? '≈' : ''}${tokens(cw.usedTokens)}`
        : `${cw.compactedPending ? '≈' : ''}${tokens(cw.usedTokens)} / ${tokens(cw.maxTokens)}`;
      const sectionTip = cw.compactedPending
        ? uiText(
            `刚完成上下文压缩${cw.preCompactPercent != null && cw.usedPercent != null ? `（原 ${cw.preCompactPercent}% -> 约 ${cw.usedPercent}%）` : ''}，下次发消息后将自动更新为服务端精确值。`,
            `Context just compacted${cw.preCompactPercent != null && cw.usedPercent != null ? ` (${cw.preCompactPercent}% -> ~${cw.usedPercent}%)` : ''}; exact provider tokens will update on your next message.`
          )
        : uiText('总用量来自最近一次模型请求，各分类占比按客户端估算折算。', 'Total usage comes from the latest model request; category shares follow client-side estimation.');
      const stepTotalIn = (cw.cacheReadTokens || 0) + (cw.inputTokens || 0);
      const stepCachePct = stepTotalIn > 0 ? `${(cw.cacheReadTokens / stepTotalIn * 100).toFixed(1)}%` : null;
      const stepNewPct = stepTotalIn > 0 ? `${(cw.inputTokens / stepTotalIn * 100).toFixed(1)}%` : null;
      const multiModels = Array.isArray(cw.models) ? cw.models : [];
      const showOrchestrator = Boolean(cw.hasOrchestrator) && multiModels.length > 1;
      return h(R.Fragment, null,
        h('div', { className: 'flex flex-col px-2 pt-1.5 pb-1', 'data-testid': 'agy-context-breakdown' },
          h('div', { className: 'flex items-center justify-between gap-2 mb-1.5', 'data-pt-tip': sectionTip },
            h('span', { className: 'text-compact text-muted-foreground' }, uiText('上下文窗口', 'Context')),
            cw.compactedPending
              ? h('span', {
                  'data-testid': 'agy-compact-pending-badge',
                  style: { fontSize: 11, padding: '1px 6px', borderRadius: 9999, background: 'color-mix(in srgb, var(--primary) 14%, transparent)', color: 'var(--primary)' }
                }, uiText('刚完成压缩（估）', 'Compacted (est.)'))
              : cw.compactions > 0 && h('span', {
                  style: { fontSize: 11, padding: '1px 6px', borderRadius: 9999, background: 'var(--secondary)', color: 'var(--muted-foreground)' }
                }, uiText(`已压缩 ${cw.compactions} 次`, `Compacted ${cw.compactions}x`))),
          h('div', { className: 'flex items-baseline justify-between gap-3 mb-2 tabular-nums', 'data-pt-tip': sectionTip },
            h('span', { className: 'text-sm font-semibold text-foreground' }, usedHeadline),
            h('span', { className: 'text-compact text-muted-foreground whitespace-nowrap' }, capacityRight)),
          h('div', {
            style: { display: 'flex', height: 6, gap: 1, borderRadius: 9999, overflow: 'hidden', background: 'var(--secondary)', marginBottom: 10 },
            role: cw.usedPercent == null ? 'img' : 'meter',
            'aria-label': t('上下文用量'),
            'aria-valuenow': cw.usedPercent ?? undefined,
            'aria-valuemin': 0,
            'aria-valuemax': 100
          },
            categories.filter(c => c.key !== 'free' && (c.percent || 0) > 0).map((c, i) => h('span', {
              key: c.key,
              style: { width: `${Math.max(0.4, c.percent || 0)}%`, background: colorFor(c, i), height: '100%' }
            }))),
          h('div', { className: 'flex flex-col gap-0.5' },
            ...categories.map((c, i) => h('div', {
              key: c.key,
              className: 'flex items-center gap-2.5 py-1 text-compact tabular-nums'
            },
              h('span', {
                style: {
                  width: 10,
                  height: 10,
                  borderRadius: 2.5,
                  flexShrink: 0,
                  background: colorFor(c, i),
                  boxShadow: c.key === 'free' ? 'inset 0 0 0 1px var(--border)' : 'none'
                }
              }),
              h('span', { className: 'flex-1 min-w-0 truncate text-secondary-foreground' }, contextCategoryName(c.label, en)),
              h('span', { className: 'text-muted-foreground text-right whitespace-nowrap' }, tokens(c.tokens)),
              h('span', { className: 'text-foreground font-medium text-right whitespace-nowrap', style: { minWidth: '3.4em' } }, c.percent == null ? '-' : `${Number(c.percent).toFixed(1)}%`)))),
          stepTotalIn > 0 && h('div', { className: 'flex flex-col gap-0.5 mt-2 pt-2 border-t border-border', 'data-testid': 'agy-step-cache-breakdown' },
            h('div', { className: 'flex items-center gap-2.5 py-0.5 text-compact tabular-nums', 'data-pt-tip': uiText('最近一次请求中命中服务端缓存直接复用的上下文 Token', 'Prompt tokens served from server cache in the latest request') },
              h('span', { style: { width: 8, height: 8, borderRadius: 9999, flexShrink: 0, background: '#2563eb' } }),
              h('span', { className: 'flex-1 min-w-0 truncate text-secondary-foreground' }, uiText('缓存复用上下文', 'Cached context')),
              h('span', { className: 'text-muted-foreground text-right whitespace-nowrap' }, tokens(cw.cacheReadTokens)),
              h('span', { className: 'text-foreground font-medium text-right whitespace-nowrap', style: { minWidth: '3.4em' } }, stepCachePct)),
            h('div', { className: 'flex items-center gap-2.5 py-0.5 text-compact tabular-nums', 'data-pt-tip': uiText('最近一次请求中新发送或未命中缓存的输入 Token', 'Fresh non-cached input tokens sent in the latest request') },
              h('span', { style: { width: 8, height: 8, borderRadius: 9999, flexShrink: 0, background: '#38bdf8' } }),
              h('span', { className: 'flex-1 min-w-0 truncate text-secondary-foreground' }, uiText('本步新增输入', 'New input')),
              h('span', { className: 'text-muted-foreground text-right whitespace-nowrap' }, tokens(cw.inputTokens)),
              h('span', { className: 'text-foreground font-medium text-right whitespace-nowrap', style: { minWidth: '3.4em' } }, stepNewPct)))),
        h(CacheObservation, { data }),
        showOrchestrator && h(R.Fragment, null,
          separator('models-separator'),
          h('div', { className: 'flex flex-col px-2 pt-1 pb-1.5 gap-2', 'data-testid': 'agy-model-contexts' },
            h('div', { className: 'text-compact text-muted-foreground' }, uiText('Orchestrator 上下文', 'Orchestrator context')),
            ...multiModels.map(entry => {
              const roleText = entry.role === 'execution' ? uiText('执行', 'Exec') : entry.role === 'planner' ? uiText('规划', 'Plan') : '';
              const barPct = Math.min(100, Math.max(0, entry.usedPercent ?? 0));
              const barColor = entry.usedPercent >= 95 ? 'var(--error)' : entry.usedPercent >= 80 ? 'var(--warning)' : entry.isCurrent ? '#2563eb' : '#60a5fa';
              return h('div', { key: entry.key, className: 'flex flex-col gap-1', 'data-pt-tip': entry.fullName || undefined },
                h('div', { className: 'flex items-center justify-between gap-2 text-compact tabular-nums' },
                  h('div', { className: 'flex items-center gap-1.5 min-w-0' },
                    h('span', {
                      style: {
                        width: 7,
                        height: 7,
                        borderRadius: 9999,
                        flexShrink: 0,
                        background: entry.isCurrent ? '#2563eb' : 'transparent',
                        border: entry.isCurrent ? 'none' : '1.5px solid var(--muted-foreground)'
                      }
                    }),
                    roleText && h('span', {
                      style: { fontSize: 11, padding: '0 4px', borderRadius: 4, background: 'var(--secondary)', color: 'var(--muted-foreground)', flexShrink: 0 }
                    }, roleText),
                    h('span', { className: `truncate ${entry.isCurrent ? 'font-medium text-foreground' : 'text-secondary-foreground'}` }, entry.shortName),
                    entry.isCurrent && h('span', {
                      style: { fontSize: 10, padding: '0 5px', borderRadius: 4, background: 'color-mix(in srgb, var(--primary) 14%, transparent)', color: 'var(--primary)', flexShrink: 0 }
                    }, uiText('当前', 'Active')),
                    entry.compactions > 0 && h('span', {
                      style: { fontSize: 10, padding: '0 4px', borderRadius: 9999, background: 'var(--secondary)', color: 'var(--muted-foreground)', flexShrink: 0 },
                      'data-pt-tip': uiText(`已压缩 ${entry.compactions} 次`, `Compacted ${entry.compactions} time(s)`)
                    }, `${entry.compactions}`)),
                  h('div', { className: 'flex items-center gap-1.5 whitespace-nowrap shrink-0' },
                    entry.usedPercent != null && h('span', { className: 'font-medium text-foreground' }, `${entry.usedPercent.toFixed(1)}%`))),
                h('div', { className: 'flex items-center gap-2 tabular-nums' },
                  h('div', { style: { flex: 1, height: 4, borderRadius: 9999, overflow: 'hidden', background: 'var(--secondary)' } },
                    h('div', { style: { width: `${barPct}%`, height: '100%', background: barColor, borderRadius: 9999 } })),
                  h('span', { style: { fontSize: 11 }, className: 'text-muted-foreground whitespace-nowrap shrink-0' }, entry.maxTokens ? `${tokens(entry.usedTokens)} / ${tokens(entry.maxTokens)}` : tokens(entry.usedTokens))));
            }))));
    }

    function SessionStatsDetails({ data }) {
      useRevision();
      if (!data?.conversationId || !data.telemetry) {
        return h('div', { className: 'flex flex-col pb-0.5', 'data-testid': 'agy-session-stats' },
          h('div', { className: 'px-2 pt-1.5 pb-1 text-compact font-medium text-muted-foreground' }, t('会话统计')),
          h('div', { className: 'px-2 py-2 text-xs text-muted-foreground' }, uiText('本会话正在生成首条回复，完成后将自动展示完整统计。', 'Generating first response; full statistics will appear shortly.')));
      }
      const stats = data.telemetry;
      return h('div', { className: 'flex flex-col pb-0.5', 'data-testid': 'agy-session-stats' },
        h('div', { className: 'px-2 pt-1.5 pb-1 text-compact font-medium text-muted-foreground' }, t('会话统计')),
        row('轮次 / 步数', `${stats.turnCount} / ${stats.stepCount}`, 'turns'),
        row('累计 Token', tokens(stats.totalTokens), 'tokens'),
        data.costUsd != null && row('API 参考费用', moneyText(data.costUsd), 'cost'),
        row('平均速度', stats.tps == null ? tokens(null) : `${stats.tps} tok/s`, 'speed'),
        h('div', { 'data-pt-tip': t('峰值为单次请求的最高平均速度。') }, row('峰值速度', stats.peakTps == null ? tokens(null) : `${stats.peakTps} tok/s`, 'peak')),
        row('最近速度', stats.latestTps == null ? tokens(null) : `${stats.latestTps} tok/s`, 'latest'),
        row('缓存命中', stats.cacheHitPercent == null ? tokens(null) : `${stats.cacheHitPercent}%`, 'cache'),
        h(CacheObservation, { data }),
        h(AgyCollapsible, { trigger: uiText('更多统计', 'More statistics'), defaultExpanded: false },
          row('输入', tokens(stats.inputTokens), 'input'),
          row('缓存读取', tokens(stats.cacheReadTokens), 'cache-tokens'),
          row('输出', tokens(stats.outputTokens), 'output'),
          row('思考 Token', tokens(stats.thinkingTokens), 'thinking'),
          row('请求次数', String(stats.requestCount), 'requests'),
          row('错误次数', String(stats.errorCount), 'errors'),
          row('工具调用', String(stats.toolCount), 'tool-count')),
        separator('time-separator'),
        row('模型用时', duration(stats.modelTimeMs), 'model'),
        row('工具用时', duration(stats.toolTimeMs), 'tools'),
        row('首 Token 延迟', duration(stats.avgTtftMs), 'ttft'));
    }

    function SpeedIcon({ tps }) {
      const deg = tps == null ? -80 : Math.round(Math.max(-105, Math.min(105, (tps - 45) * 2.2)));
      return h('svg', { width: 16, height: 16, viewBox: '0 0 24 24', fill: 'none', stroke: 'currentColor', strokeLinecap: 'round', strokeLinejoin: 'round', className: 'shrink-0', 'aria-hidden': true },
        h('circle', { cx: 12, cy: 12, r: 9.1, strokeWidth: 2.15 }),
        h('path', { d: 'M7.7 16.3a6.1 6.1 0 1 1 8.6 0', strokeWidth: 1.55, strokeOpacity: 0.35 }),
        h('line', { x1: 12, y1: 12.2, x2: 12, y2: 6.4, strokeWidth: 2, style: { transformOrigin: '12px 12.2px', transform: `rotate(${deg}deg)`, transition: 'transform 220ms ease-out' } }),
        h('circle', { cx: 12, cy: 12.2, r: 1.5, fill: 'currentColor', stroke: 'none' }));
    }

    function ComposerQuotaInline() {
      useRevision();
      const groups = serializeQuotaGroups(account?.groups);
      if (!groups.length) return null;
      const geminiGroup = groups.find(g => {
        const text = `${g?.displayName || ''} ${(g?.buckets || []).map(b => b?.bucketId || '').join(' ')}`;
        if (/claude|gpt|\b3p\b/i.test(text)) return false;
        if (/argon/i.test(text) && groups.some(other => /gemini/i.test(other?.displayName || '') && !/argon/i.test(other?.displayName || ''))) return false;
        return /gemini/i.test(text);
      }) || groups.find(g => !/claude|gpt|\b3p\b/i.test(`${g?.displayName || ''} ${(g?.buckets || []).map(b => b?.bucketId || '').join(' ')}`));
      if (!geminiGroup || !Array.isArray(geminiGroup.buckets) || !geminiGroup.buckets.length) return null;
      const valid = geminiGroup.buckets.filter(b => typeof b.remainingFraction === 'number' && Number.isFinite(b.remainingFraction));
      if (!valid.length) return null;
      const fiveH = valid.find(b => b.window === '5h') || null;
      const weekly = valid.find(b => b.window === 'weekly') || null;
      if (!fiveH && !weekly) return null;
      const pctOf = b => Math.max(0, Math.min(100, Math.round(b.remainingFraction * 100)));
      const colorOf = p => p <= 15 ? '#ef4444' : p <= 49 ? '#f59e0b' : '#10b981';
      const cdOf = b => {
        if (!b?.resetTimeMs) return '';
        const fn = globalThis.__agyAccounts?.formatCompactCountdown;
        if (typeof fn === 'function') {
          try { return fn(b.resetTimeMs, Date.now(), options.language === 'en' ? 'en' : 'zh') || ''; } catch {}
        }
        const diff = Math.max(0, b.resetTimeMs - Date.now());
        if (diff <= 0) return '';
        const mins = Math.ceil(diff / 60000);
        if (mins >= 1440) return `${Math.floor(mins / 1440)}d${Math.floor((mins % 1440) / 60)}h`;
        if (mins >= 60) return `${Math.floor(mins / 60)}h${mins % 60}m`;
        return `${mins}m`;
      };
      const tipLines = [];
      if (fiveH) tipLines.push(`Gemini 5H：${pctOf(fiveH)}%${cdOf(fiveH) ? `（${cdOf(fiveH)} 后重置）` : ''}`);
      if (weekly) tipLines.push(`Gemini 周限额：${pctOf(weekly)}%${cdOf(weekly) ? `（${cdOf(weekly)} 后重置）` : ''}`);
      tipLines.push(uiText('点击立即刷新额度', 'Click to refresh quota'));
      const renderItem = (label, bucket) => {
        if (!bucket) return null;
        const pct = pctOf(bucket);
        const col = colorOf(pct);
        return h('span', { className: 'agy-cq-item', key: label },
          h('span', { className: 'agy-cq-label' }, label),
          h('span', { className: 'agy-cq-track' },
            h('span', { className: 'agy-cq-fill', style: { width: `${pct}%`, background: col } })),
          h('span', { className: 'agy-cq-pct', style: { color: col } }, `${pct}%`));
      };
      return h('span', {
        className: 'agy-composer-quota',
        'data-testid': 'agy-composer-quota',
        'data-pt-tip': tipLines.join('\n'),
        title: tipLines.join('\n'),
        onClick: e => { e.stopPropagation(); void refreshAccount(true).catch(() => {}); }
      },
        renderItem('5H', fiveH),
        fiveH && weekly && h('span', { className: 'agy-cq-sep', 'aria-hidden': true }),
        renderItem(uiText('周', 'Wk'), weekly));
    }

    const mountedComposerIds = new Set();
    const liveStreamSpeedMap = new Map();
    const liveSpeedListeners = new Map();
    let lastRunningHighlightKey = '';

    const emitLiveSpeed = cid => {
      const set = liveSpeedListeners.get(cid);
      if (!set) return;
      for (const fn of set) { try { fn(); } catch {} }
    };
    const getLiveStreamTps = cid => {
      if (!cid) return null;
      const rec = liveStreamSpeedMap.get(cid);
      if (!rec || rec.tps == null || rec.tps <= 0) return null;
      if (Date.now() - rec.lastGrowthAt > 2600) return null;
      return rec.tps;
    };

    function useLiveStreamTps(cid) {
      const [tps, setTps] = R.useState(() => getLiveStreamTps(cid));
      R.useEffect(() => {
        setTps(getLiveStreamTps(cid));
        if (!cid) return;
        let set = liveSpeedListeners.get(cid);
        if (!set) { set = new Set(); liveSpeedListeners.set(cid, set); }
        const onUpdate = () => setTps(getLiveStreamTps(cid));
        set.add(onUpdate);
        return () => {
          set.delete(onUpdate);
          if (!set.size) liveSpeedListeners.delete(cid);
        };
      }, [cid]);
      return tps;
    }

    function LiveSpeedControl({ convId, stats, data }) {
      const streamTps = useLiveStreamTps(convId);
      const liveSpeed = streamTps ?? stats?.latestTps ?? stats?.tps ?? null;
      if (!data?.conversationId && liveSpeed == null) return null;
      const speedColor = liveSpeed == null ? undefined : liveSpeed >= 60 ? 'var(--success,#10b981)' : liveSpeed < 25 ? 'var(--warning,#f59e0b)' : undefined;
      const speedTip = liveSpeed != null
        ? `${t('会话统计')} ${liveSpeed} tok/s${streamTps != null ? uiText('（实时流式采样）', ' (live stream)') : ''}`
        : t('会话统计');
      const trigger = h(AgyTriggerButton, {
        size: liveSpeed != null ? 'sm' : 'icon',
        'aria-label': t('会话统计'),
        'data-testid': 'agy-speed-stats-trigger',
        'data-pt-tip': speedTip,
        style: { color: speedColor }
      }, h(SpeedIcon, { tps: liveSpeed }), liveSpeed != null ? h('span', { className: 'text-sm tabular-nums agy-composer-label' }, `${liveSpeed} tok/s`) : null);
      return h(AgyPopover, {
        trigger,
        width: 288,
        testId: 'agy-stats-popup',
        ariaLabel: t('会话统计')
      }, h(SessionStatsDetails, { data }));
    }

    function NativeEntry({ data, conversationId }) {
      const convId = conversationId || data?.conversationId || '';
      const ownedData = data && convId && data.conversationId === convId ? data : null;
      const hasData = Boolean(ownedData?.conversationId);
      const showRing = Boolean(hasData && options.contextRing);
      const showSpeed = Boolean(convId && options.speedStats);
      const showQuota = Boolean(options.overviewQuota);
      if (!showRing && !showSpeed && !showQuota) return null;
      const cw = ownedData?.contextWindow || {}, stats = ownedData?.telemetry || {};
      const compactPrefix = cw.compactedPending ? '≈' : '';
      const ringText = cw.usedPercent == null
        ? ((cw.usedTokens || 0) > 0 ? `${compactPrefix}${tokens(cw.usedTokens)}` : '')
        : (cw.usedPercent > 0 ? `${compactPrefix}${cw.usedPercent}%` : '');
      const ringTip = cw.compactedPending
        ? uiText(
            `刚完成压缩${cw.preCompactPercent != null && cw.usedPercent != null ? `（原 ${cw.preCompactPercent}% -> 约 ${cw.usedPercent}%）` : ''}，下次发消息后更新精确值`,
            `Just compacted${cw.preCompactPercent != null && cw.usedPercent != null ? ` (${cw.preCompactPercent}% -> ~${cw.usedPercent}%)` : ''}; exact usage updates on next message`
          )
        : (ringText ? `${t('上下文窗口')} ${ringText}` : t('上下文窗口'));
      const ringTrigger = showRing ? h(AgyTriggerButton, {
        size: ringText ? 'sm' : 'icon',
        'aria-label': t('上下文窗口'),
        'data-testid': 'agy-context-ring-trigger',
        'data-pt-tip': ringTip,
        style: { color: cw.usedPercent >= 95 ? 'var(--error,#ef4444)' : cw.usedPercent >= 80 ? 'var(--warning,#f59e0b)' : undefined }
      }, h(Ring, { percent: cw.usedPercent }), ringText ? h('span', { className: 'text-sm tabular-nums agy-composer-label' }, ringText) : null) : null;

      return h('span', { className: 'inline-flex items-center gap-0.5' },
        showRing && wrapSafe(h(AgyPopover, {
          trigger: ringTrigger,
          width: 320,
          testId: 'agy-context-popup',
          ariaLabel: t('上下文窗口')
        }, h(ContextDetails, { data: ownedData }))),
        showSpeed && wrapSafe(h(LiveSpeedControl, { convId, stats, data: ownedData })),
        showQuota && wrapSafe(h(ComposerQuotaInline)));
    }

    function resolveComposerQuota(modelLabel) {
      const groups = account?.groups;
      if (!Array.isArray(groups) || !groups.length) return null;
      const label = String(modelLabel || adapter.capabilities?.()?.model || '');
      const hasArgon = groups.some(g => /argon/i.test(g?.displayName || '') || (g?.buckets || []).some(b => /argon/i.test(b?.bucketId || '')));
      const wantKey = /claude|gpt/i.test(label) ? 'claude' : (hasArgon && /argon/i.test(label)) ? 'argon' : 'gemini';
      const matchGroup = groups.find(g => {
        const text = `${g?.displayName || ''} ${(g?.buckets || []).map(b => b?.bucketId || '').join(' ')}`;
        if (wantKey === 'claude') return /claude|gpt|\b3p\b/i.test(text);
        if (wantKey === 'argon') return /argon/i.test(text);
        return /gemini/i.test(text);
      }) || groups[0];
      if (!matchGroup) return null;
      const readFrac = b => {
        const raw = b?.remaining?.case === 'remainingFraction' ? b.remaining.value : b?.remainingFraction;
        return typeof raw === 'number' && Number.isFinite(raw) ? Math.max(0, Math.min(1, raw)) : null;
      };
      const buckets = (Array.isArray(matchGroup.buckets) ? matchGroup.buckets : []).filter(b => b && b.disabled !== true).map(b => ({
        window: b?.window === 'weekly' || /weekly/i.test(b?.bucketId || '') ? 'weekly' : '5h',
        fraction: readFrac(b)
      })).filter(b => b.fraction != null);
      if (!buckets.length) return null;
      const fiveH = buckets.find(b => b.window === '5h') || null;
      const weekly = buckets.find(b => b.window === 'weekly') || null;
      const mode = options.composerQuotaHaloWindow || 'auto';
      const active = mode === 'weekly'
        ? (weekly || fiveH)
        : mode === '5h'
          ? (fiveH || weekly)
          : (fiveH && weekly) ? (weekly.fraction < fiveH.fraction ? weekly : fiveH) : (fiveH || weekly);
      return active ? { fraction: active.fraction, window: active.window, groupName: matchGroup.displayName || '' } : null;
    }

    const BEAM_PALETTES = {
      gemini: [
        [0.26, 0.52, 0.96, 1],
        [0.61, 0.45, 0.80, 1],
        [0.92, 0.26, 0.21, 1],
        [0.98, 0.55, 0.20, 1],
        [0.98, 0.74, 0.02, 1],
        [0.20, 0.66, 0.33, 1]
      ],
      aurora: [
        [0.16, 0.88, 0.62, 1],
        [0.15, 0.74, 0.98, 1],
        [0.46, 0.38, 0.98, 1],
        [0.86, 0.44, 0.98, 1]
      ],
      colorful: [
        [0.20, 0.82, 0.44, 1],
        [0.18, 0.58, 0.95, 1],
        [0.68, 0.34, 0.95, 1],
        [0.98, 0.34, 0.64, 1],
        [0.98, 0.62, 0.22, 1]
      ],
      neon: [
        [0.00, 0.84, 0.98, 1],
        [0.28, 0.40, 1.00, 1],
        [0.82, 0.20, 0.98, 1],
        [0.98, 0.20, 0.58, 1]
      ]
    };
    const BEAM_QUOTA_PALETTES = {
      ok: [[0.05, 0.58, 0.53, 0.45], [0.06, 0.73, 0.51, 1], [0.20, 0.83, 0.60, 1], [0.06, 0.73, 0.51, 0.45]],
      warning: [[0.85, 0.47, 0.02, 0.45], [0.96, 0.62, 0.04, 1], [0.98, 0.75, 0.14, 1], [0.96, 0.62, 0.04, 0.45]],
      critical: [[0.86, 0.15, 0.15, 0.45], [0.94, 0.27, 0.27, 1], [0.97, 0.44, 0.44, 1], [0.94, 0.27, 0.27, 0.45]]
    };
    const BEAM_VERT_SRC = 'attribute vec2 a_pos;void main(){gl_Position=vec4(a_pos,0.0,1.0);}';
    const BEAM_FRAG_SRC = `
      precision highp float;
      const float PI = 3.14159265359;
      uniform vec2 u_res;
      uniform float u_dpr;
      uniform vec2 u_size;
      uniform float u_pad;
      uniform float u_radius;
      uniform float u_phase;
      uniform float u_arc;
      uniform float u_glow;
      uniform float u_intensity;
      uniform float u_fade;
      uniform float u_dark;
      uniform vec4 u_colors[8];
      uniform int u_count;
      float sdRoundedBox(vec2 p, vec2 hs, float r) {
        vec2 q = abs(p) - (hs - r);
        return length(max(q, vec2(0.0))) + min(max(q.x, q.y), 0.0) - r;
      }
      float perimeterParam(vec2 p, vec2 hs, float r) {
        vec2 ih = max(hs - r, vec2(0.0));
        float q = PI * r * 0.5;
        float L = 4.0 * ih.x + 4.0 * ih.y + 4.0 * q;
        float baseBL = ih.y + q + 2.0 * ih.x;
        float baseL = baseBL + q;
        float baseTL = baseL + 2.0 * ih.y;
        float baseTR = baseTL + q + 2.0 * ih.x;
        vec2 ap = abs(p);
        float s;
        if (ap.x > ih.x && ap.y > ih.y) {
          vec2 v = ap - ih;
          float ang = atan(v.y, v.x);
          if (p.x >= 0.0 && p.y >= 0.0) s = ih.y + r * ang;
          else if (p.x < 0.0 && p.y >= 0.0) s = baseBL + r * (PI * 0.5 - ang);
          else if (p.x < 0.0) s = baseTL + r * ang;
          else s = baseTR + r * (PI * 0.5 - ang);
        } else if ((hs.x - ap.x) < (hs.y - ap.y)) {
          if (p.x >= 0.0) s = p.y >= 0.0 ? p.y : L + p.y;
          else s = baseL + (ih.y - p.y);
        } else {
          if (p.y >= 0.0) s = ih.y + q + (ih.x - p.x);
          else s = baseTL + q + (p.x + ih.x);
        }
        return fract(s / max(L, 0.001));
      }
      vec4 getColor(int idx) {
        if (idx <= 0) return u_colors[0];
        if (idx == 1) return u_colors[1];
        if (idx == 2) return u_colors[2];
        if (idx == 3) return u_colors[3];
        if (idx == 4) return u_colors[4];
        if (idx == 5) return u_colors[5];
        if (idx == 6) return u_colors[6];
        return u_colors[7];
      }
      vec4 samplePalette(float t) {
        if (u_count <= 1) return u_colors[0];
        float x = fract(t) * float(u_count);
        int i = int(floor(x));
        if (i >= u_count) i = 0;
        int j = i + 1;
        if (j >= u_count) j = 0;
        float f = x - floor(x);
        return mix(getColor(i), getColor(j), f);
      }
      void main() {
        if (u_fade <= 0.001) { gl_FragColor = vec4(0.0); return; }
        vec2 pos = vec2(gl_FragCoord.x, u_res.y - gl_FragCoord.y) / u_dpr;
        vec2 hs = u_size * 0.5;
        float r = min(u_radius, min(hs.x, hs.y));
        vec2 p = pos - (vec2(u_pad) + hs);
        float sd = sdRoundedBox(p, hs, r);
        if (sd > u_pad || sd < -2.4) { gl_FragColor = vec4(0.0); return; }
        float distOut = max(0.0, sd);
        float distIn = max(0.0, -sd);
        vec4 acc = vec4(0.0);
        float aParam = perimeterParam(p, hs, r);
        float tt = u_arc >= 0.99 ? fract(aParam - u_phase) : (fract(aParam - u_phase) - (1.0 - u_arc)) / u_arc;
        if (tt >= 0.0) {
          float profile = u_arc >= 0.99 ? (0.72 + 0.28 * pow(sin(PI * clamp(tt, 0.0, 1.0)), 2.0)) : pow(sin(PI * clamp(tt, 0.0, 1.0)), 1.2);
          float crispBoost = mix(1.18, 1.08, u_dark);
          float crisp = crispBoost * (1.0 - smoothstep(0.55, 1.95, abs(sd)));
          float outerGlow = mix(0.42, 0.62, u_dark) * exp(-distOut / 2.2) * smoothstep(2.0, 0.0, distIn);
          vec4 c4 = samplePalette(tt);
          float w = (crisp + outerGlow) * profile * clamp(c4.a, 0.0, 1.0);
          acc += vec4(c4.rgb * w, w);
        }
        float total = acc.a;
        if (total <= 0.0001) { gl_FragColor = vec4(0.0); return; }
        vec3 rgb = acc.rgb / total;
        float alpha = clamp(total * u_intensity * u_fade, 0.0, 1.0);
        gl_FragColor = vec4(rgb * alpha, alpha);
      }
    `;

    let cachedAccentProbe = null;
    function resolveAccentRgb() {
      try {
        const doc = document.documentElement;
        if (!doc || typeof document.createElement !== 'function') return [0.26, 0.52, 0.96];
        if (!cachedAccentProbe) {
          const canvas = document.createElement('canvas');
          canvas.width = 1; canvas.height = 1;
          cachedAccentProbe = canvas.getContext?.('2d', { willReadFrequently: true }) || null;
        }
        const probe = document.createElement('span');
        probe.style.cssText = 'position:fixed;left:-9999px;color:var(--primary,#4285F4);pointer-events:none';
        document.body?.append(probe);
        const cssColor = getComputedStyle(probe).color;
        probe.remove();
        if (cachedAccentProbe && cssColor) {
          cachedAccentProbe.clearRect(0, 0, 1, 1);
          cachedAccentProbe.fillStyle = cssColor;
          cachedAccentProbe.fillRect(0, 0, 1, 1);
          const d = cachedAccentProbe.getImageData(0, 0, 1, 1).data;
          if (d[3] > 0) return [d[0] / 255, d[1] / 255, d[2] / 255];
        }
      } catch {}
      return [0.26, 0.52, 0.96];
    }

    function resolveBeamColors(paletteKey, quotaTone) {
      if (paletteKey === 'quota' && quotaTone && BEAM_QUOTA_PALETTES[quotaTone]) {
        return BEAM_QUOTA_PALETTES[quotaTone];
      }
      if (paletteKey === 'accent' || (paletteKey === 'quota' && !quotaTone)) {
        const [r, g, b] = resolveAccentRgb();
        const hi = [Math.min(1, r * 1.18 + 0.12), Math.min(1, g * 1.18 + 0.12), Math.min(1, b * 1.18 + 0.12)];
        return [[r, g, b, 0.32], [r, g, b, 1], [hi[0], hi[1], hi[2], 1], [r, g, b, 0.32]];
      }
      return BEAM_PALETTES[paletteKey] || BEAM_PALETTES.gemini;
    }

    function initBeamGl(canvas) {
      const gl = canvas.getContext?.('webgl', { alpha: true, antialias: false, premultipliedAlpha: true, depth: false, stencil: false, preserveDrawingBuffer: false })
        || canvas.getContext?.('experimental-webgl', { alpha: true, antialias: false, premultipliedAlpha: true, depth: false, stencil: false });
      if (!gl) return null;
      const compile = (type, src) => {
        const sh = gl.createShader(type);
        gl.shaderSource(sh, src);
        gl.compileShader(sh);
        if (!gl.getShaderParameter(sh, gl.COMPILE_STATUS)) { gl.deleteShader(sh); return null; }
        return sh;
      };
      const vs = compile(gl.VERTEX_SHADER, BEAM_VERT_SRC);
      const fs = compile(gl.FRAGMENT_SHADER, BEAM_FRAG_SRC);
      if (!vs || !fs) { if (vs) gl.deleteShader(vs); if (fs) gl.deleteShader(fs); return null; }
      const prog = gl.createProgram();
      gl.attachShader(prog, vs);
      gl.attachShader(prog, fs);
      gl.linkProgram(prog);
      gl.deleteShader(vs);
      gl.deleteShader(fs);
      if (!gl.getProgramParameter(prog, gl.LINK_STATUS)) { gl.deleteProgram(prog); return null; }
      const buf = gl.createBuffer();
      gl.bindBuffer(gl.ARRAY_BUFFER, buf);
      gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]), gl.STATIC_DRAW);
      const loc = gl.getAttribLocation(prog, 'a_pos');
      gl.enableVertexAttribArray(loc);
      gl.vertexAttribPointer(loc, 2, gl.FLOAT, false, 0, 0);
      gl.useProgram(prog);
      const u = name => gl.getUniformLocation(prog, name);
      return {
        gl, prog, buf,
        loc: {
          res: u('u_res'), dpr: u('u_dpr'), size: u('u_size'), pad: u('u_pad'), radius: u('u_radius'),
          phase: u('u_phase'), arc: u('u_arc'), glow: u('u_glow'), intensity: u('u_intensity'),
          fade: u('u_fade'), dark: u('u_dark'), colors: u('u_colors[0]'), count: u('u_count')
        }
      };
    }

    function ComposerWorkingBeam({ box, active, paletteKey, quotaTone }) {
      const canvasRef = R.useRef(null);
      const [fallback, setFallback] = R.useState(false);
      const animRef = R.useRef({
        phase: 0.62, fade: 0, lastTs: 0, raf: 0, glState: null, glFailed: false,
        active: false, box: { w: 0, h: 0, r: 20 }, paletteKey: 'gemini', quotaTone: ''
      });
      animRef.current.active = Boolean(active);
      animRef.current.box = box;
      animRef.current.paletteKey = paletteKey || 'gemini';
      animRef.current.quotaTone = quotaTone || '';

      R.useEffect(() => {
        const st = animRef.current;
        if (st.glFailed) return;
        const shouldRun = st.active || st.fade > 0.001;
        if (!shouldRun || st.box.w < 20 || st.box.h < 20) return;
        const canvas = canvasRef.current;
        if (!canvas) return;
        if (!st.glState) {
          st.glState = initBeamGl(canvas);
          if (!st.glState) { st.glFailed = true; setFallback(true); return; }
        }
        const reduced = Boolean(globalThis.matchMedia?.('(prefers-reduced-motion: reduce)')?.matches);
        const pad = 6;
        const drawFrame = now => {
          st.raf = 0;
          const dt = st.lastTs ? Math.min(0.05, Math.max(0, (now - st.lastTs) / 1000)) : 0.016;
          st.lastTs = now;
          if (st.active) st.fade = Math.min(1, st.fade + dt / 0.48);
          else st.fade = Math.max(0, st.fade - dt / 0.55);
          if (!reduced) st.phase = (st.phase + dt / 2.8) % 1;
          const glState = st.glState;
          if (!glState) return;
          const { gl, loc } = glState;
          const dpr = Math.min(2, Math.max(1, globalThis.devicePixelRatio || 1));
          const cssW = st.box.w + pad * 2, cssH = st.box.h + pad * 2;
          const pxW = Math.max(1, Math.round(cssW * dpr)), pxH = Math.max(1, Math.round(cssH * dpr));
          if (canvas.width !== pxW || canvas.height !== pxH) {
            canvas.width = pxW;
            canvas.height = pxH;
            gl.viewport(0, 0, pxW, pxH);
          }
          if (st.fade <= 0.001) {
            gl.clearColor(0, 0, 0, 0);
            gl.clear(gl.COLOR_BUFFER_BIT);
            st.lastTs = 0;
            return;
          }
          const isDark = Boolean(document.documentElement?.classList?.contains('dark'));
          const colors = resolveBeamColors(st.paletteKey, st.quotaTone);
          const flat = new Float32Array(32);
          const count = Math.min(8, colors.length);
          for (let i = 0; i < count; i++) {
            flat[i * 4] = colors[i][0];
            flat[i * 4 + 1] = colors[i][1];
            flat[i * 4 + 2] = colors[i][2];
            flat[i * 4 + 3] = colors[i][3] ?? 1;
          }
          const easedFade = st.fade * st.fade * (3 - 2 * st.fade);
          gl.useProgram(glState.prog);
          gl.uniform2f(loc.res, pxW, pxH);
          gl.uniform1f(loc.dpr, dpr);
          gl.uniform2f(loc.size, st.box.w, st.box.h);
          gl.uniform1f(loc.pad, pad);
          gl.uniform1f(loc.radius, Math.max(4, Math.min(st.box.r, st.box.w / 2, st.box.h / 2)));
          gl.uniform1f(loc.phase, st.phase);
          gl.uniform1f(loc.arc, 1.0);
          gl.uniform1f(loc.glow, isDark ? 12.5 : 9.0);
          gl.uniform1f(loc.intensity, isDark ? 0.96 : 0.90);
          gl.uniform1f(loc.fade, easedFade);
          gl.uniform1f(loc.dark, isDark ? 1.0 : 0.0);
          gl.uniform4fv(loc.colors, flat);
          gl.uniform1i(loc.count, count);
          gl.clearColor(0, 0, 0, 0);
          gl.clear(gl.COLOR_BUFFER_BIT);
          gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
          const keepGoing = st.active ? (!reduced || st.fade < 1) : st.fade > 0.001;
          if (keepGoing) st.raf = requestAnimationFrame(drawFrame);
          else st.lastTs = 0;
        };
        if (!st.raf) {
          st.lastTs = 0;
          st.raf = requestAnimationFrame(drawFrame);
        }
      }, [active, box.w, box.h, box.r, paletteKey, quotaTone]);

      R.useEffect(() => () => {
        const st = animRef.current;
        if (st.raf) { cancelAnimationFrame(st.raf); st.raf = 0; }
        if (st.glState) {
          try {
            const { gl, prog, buf } = st.glState;
            gl.deleteBuffer(buf);
            gl.deleteProgram(prog);
            gl.getExtension?.('WEBGL_lose_context')?.loseContext?.();
          } catch {}
          st.glState = null;
        }
      }, []);

      if (box.w < 20 || box.h < 20) return null;
      if (fallback) {
        const pad = 5, inset = 0.5;
        const r = Math.max(4, Math.min(box.r, (box.w - inset * 2) / 2, (box.h - inset * 2) / 2));
        const left = pad + inset, top = pad + inset, right = pad + box.w - inset, bottom = pad + box.h - inset;
        const d = `M ${left + r} ${top} H ${right - r} A ${r} ${r} 0 0 1 ${right} ${top + r} V ${bottom - r} A ${r} ${r} 0 0 1 ${right - r} ${bottom} H ${left + r} A ${r} ${r} 0 0 1 ${left} ${bottom - r} V ${top + r} A ${r} ${r} 0 0 1 ${left + r} ${top} Z`;
        const cols = resolveBeamColors(paletteKey, quotaTone);
        const toHex = c => `rgb(${Math.round(c[0] * 255)},${Math.round(c[1] * 255)},${Math.round(c[2] * 255)})`;
        const gradId = `agy-beam-fb-${paletteKey || 'gemini'}`;
        return h('svg', {
          className: 'agy-beam-fallback-svg',
          'data-testid': 'agy-composer-working-beam',
          'data-active': active ? 'true' : 'false',
          'data-palette': paletteKey || 'gemini',
          viewBox: `0 0 ${(box.w + pad * 2).toFixed(1)} ${(box.h + pad * 2).toFixed(1)}`,
          fill: 'none',
          'aria-hidden': true
        },
          h('defs', null,
            h('linearGradient', { id: gradId, x1: '0%', y1: '0%', x2: '100%', y2: '100%' },
              h('stop', { offset: '0%', stopColor: toHex(cols[0]) }),
              h('stop', { offset: '50%', stopColor: toHex(cols[Math.floor(cols.length / 2)]) }),
              h('stop', { offset: '100%', stopColor: toHex(cols[cols.length - 1]) }))),
          h('path', {
            className: 'agy-beam-fallback-arc',
            d, pathLength: 100, stroke: `url(#${gradId})`, strokeWidth: 2, strokeLinecap: 'round'
          }));
      }
      return h('canvas', {
        ref: canvasRef,
        className: 'agy-beam-canvas',
        'data-testid': 'agy-composer-working-beam',
        'data-active': active ? 'true' : 'false',
        'data-palette': paletteKey || 'gemini',
        'aria-hidden': true
      });
    }

    function ComposerHalo({ frame, modelLabel, conversationId, running }) {
      useRevision();
      const [box, setBox] = R.useState(() => ({ w: 0, h: 0, r: 20 }));
      R.useEffect(() => {
        if (!frame) return;
        const measure = () => {
          const rect = frame.getBoundingClientRect?.();
          if (!rect || rect.width < 20 || rect.height < 20) return;
          const radius = parseFloat(getComputedStyle(frame).borderRadius) || 20;
          setBox(prev => (Math.abs(prev.w - rect.width) < 0.5 && Math.abs(prev.h - rect.height) < 0.5 && Math.abs(prev.r - radius) < 0.5)
            ? prev
            : { w: rect.width, h: rect.height, r: radius });
        };
        measure();
        if (typeof ResizeObserver === 'function') {
          const ro = new ResizeObserver(measure);
          ro.observe(frame);
          return () => ro.disconnect();
        }
      }, [frame]);

      const showBeam = Boolean(options.composerWorkingBeam);
      if (!showBeam || box.w < 20 || box.h < 20) return null;
      const quotaInfo = options.composerWorkingBeamPalette === 'quota' ? resolveComposerQuota(modelLabel) : null;
      const pct = quotaInfo ? Math.max(0, Math.min(100, quotaInfo.fraction * 100)) : null;
      const tone = pct == null ? '' : pct < 20 ? 'critical' : pct < 50 ? 'warning' : 'ok';
      const exec = conversationId ? adapter.executionState?.(conversationId) : null;
      const beamActive = Boolean(
        (conversationId && exec?.conversationId === conversationId && isExecActive(exec))
        || (!exec && running)
      );
      return h(ComposerWorkingBeam, {
        box,
        active: beamActive,
        paletteKey: options.composerWorkingBeamPalette || 'gemini',
        quotaTone: tone
      });
    }

    function renderRoot(key, parent, before, source, element, kind, sig) {
      let entry = roots.get(key);
      let created = false;
      if (!entry || !entry.mount.isConnected) {
        if (entry) { try { entry.root.unmount(); } catch {} entry.mount.remove(); }
        const mountEl = document.createElement('span');
        mountEl.dataset.agyPowertoolsRoot = kind;
        mountEl.className = kind === 'quota-halo' ? 'agy-quota-halo-root' : 'inline-flex items-center shrink-0';
        parent.insertBefore(mountEl, before || null);
        entry = { root: globalThis.ReactDOM.createRoot(mountEl), mount: mountEl, parent, source, kind, sig: undefined };
        roots.set(key, entry);
        created = true;
      } else if (entry.parent !== parent || (before ? (before !== entry.mount && entry.mount.nextSibling !== before) : entry.mount.nextSibling !== null)) {
        parent.insertBefore(entry.mount, before || null);
        entry.parent = parent;
        entry.source = source;
      }
      if (!created && sig !== undefined && entry.sig === sig) return;
      entry.sig = sig;
      entry.root.render(wrapSafe(element));
    }

    function clearRunningSidebarHighlight() {
      lastRunningHighlightKey = '';
      for (const el of document.querySelectorAll('[data-agy-running-conv]')) {
        el.removeAttribute('data-agy-running-conv');
      }
    }

    function syncRunningSidebarHighlight(execution = null, forceDom = false) {
      if (disposed || !options.enabled) {
        if (lastRunningHighlightKey || document.querySelector('[data-agy-running-conv]')) clearRunningSidebarHighlight();
        return;
      }
      const runningSet = new Set(adapter.runningConversationIds?.() || []);
      const activeId = currentId();
      if (activeId) {
        const exec = execution?.conversationId === activeId ? execution : adapter.executionState?.(activeId);
        if (exec) {
          if (isExecActive(exec)) runningSet.add(activeId);
          else runningSet.delete(activeId);
        }
      }
      const runningKey = [...runningSet].sort().join(',');
      if (!forceDom && runningKey === lastRunningHighlightKey) return;
      lastRunningHighlightKey = runningKey;
      const nav = document.querySelector('[role="navigation"][aria-label="Sidebar"], [role="navigation"][aria-label="边栏"], [role="navigation"][aria-label="侧边栏"], [role="navigation"][aria-label="側邊欄"], nav[aria-label]');
      const links = nav
        ? [...nav.querySelectorAll('a[href^="/c/"]')]
        : [...document.querySelectorAll('a[href^="/c/"]')].filter(link => !link.closest('[data-testid="conversation-view"]'));
      const activeTargets = new Set();
      if (runningSet.size > 0) {
        for (const link of links) {
          const href = link.getAttribute('href') || '';
          const match = href.match(/^\/c\/([^/?#]+)/);
          if (!match) continue;
          const cid = match[1];
          if (!runningSet.has(cid)) continue;
          const target = link.closest('.agy-sidebar-row') || link;
          activeTargets.add(target);
          if (target.getAttribute('data-agy-running-conv') !== '1') {
            target.setAttribute('data-agy-running-conv', '1');
          }
        }
      }
      for (const el of document.querySelectorAll('[data-agy-running-conv]')) {
        if (!activeTargets.has(el)) el.removeAttribute('data-agy-running-conv');
      }
    }

    function sampleLiveStreamSpeed() {
      if (disposed || !options.enabled || !options.speedStats) {
        if (liveStreamSpeedMap.size) {
          const keys = [...liveStreamSpeedMap.keys()];
          liveStreamSpeedMap.clear();
          for (const k of keys) emitLiveSpeed(k);
        }
        return false;
      }
      const targetIds = new Set(mountedComposerIds);
      const activeId = currentId();
      if (activeId) targetIds.add(activeId);
      const now = Date.now();
      let anyJustFinished = false;

      for (const [cid, rec] of liveStreamSpeedMap) {
        if (!targetIds.has(cid) && now - (rec.lastGrowthAt || 0) > 6000) {
          liveStreamSpeedMap.delete(cid);
        }
      }

      for (const cid of targetIds) {
        const exec = adapter.executionState?.(cid);
        if (!exec || exec.conversationId !== cid || !isExecActive(exec)) {
          if (liveStreamSpeedMap.delete(cid)) {
            emitLiveSpeed(cid);
            anyJustFinished = true;
          }
          continue;
        }
        const tok = Number(exec.live?.streamTokens || 0);
        const stepKey = `${exec.turnStartStepIndex ?? ''}:${exec.live?.streamStepIndex ?? ''}`;
        let rec = liveStreamSpeedMap.get(cid);
        if (!rec || rec.stepKey !== stepKey || tok + 1 < (rec.samples.at(-1)?.tok ?? 0)) {
          rec = { stepKey, samples: tok > 0 ? [{ t: now, tok }] : [], tps: rec?.tps ?? null, lastGrowthAt: rec?.lastGrowthAt || 0 };
          liveStreamSpeedMap.set(cid, rec);
          continue;
        }
        const prevTok = rec.samples.at(-1)?.tok ?? 0;
        if (tok > prevTok) {
          rec.samples.push({ t: now, tok });
          rec.lastGrowthAt = now;
          while (rec.samples.length > 2 && now - rec.samples[0].t > 2400) rec.samples.shift();
          if (rec.samples.length >= 2) {
            const first = rec.samples[0];
            const lastS = rec.samples[rec.samples.length - 1];
            const dt = (lastS.t - first.t) / 1000;
            const dTok = lastS.tok - first.tok;
            if (dt >= 0.25 && dTok > 0) {
              const raw = Math.max(0.1, Math.min(999.9, dTok / dt));
              const smoothed = rec.tps != null ? (rec.tps * 0.35 + raw * 0.65) : raw;
              const nextTps = Math.round(smoothed * 10) / 10;
              if (nextTps !== rec.tps) {
                rec.tps = nextTps;
                emitLiveSpeed(cid);
              }
            }
          }
        } else if (rec.tps != null && rec.lastGrowthAt > 0 && now - rec.lastGrowthAt > 2600) {
          rec.tps = null;
          emitLiveSpeed(cid);
        }
      }
      return anyJustFinished;
    }

    function mount() {
      if (disposed) return;
      const activeId = currentId();
      if (mountedConversationId !== activeId) {
        mountedConversationId = activeId;
        if (activeId && stateCache.has(activeId)) { state = stateCache.get(activeId); lastId = activeId; }
        emit();
        if (activeId && state?.conversationId !== activeId) void refresh();
      }
      getLocalizer()?.apply(options.enabled ? options.language : 'en', options.enabled);

      for (const [key, entry] of roots) {
        if (!entry.mount.isConnected || !entry.source.isConnected || (entry.kind === 'quota-halo' && !options.composerWorkingBeam)) {
          try { entry.root.unmount(); } catch {}
          entry.mount.remove();
          roots.delete(key);
        }
      }
      if (!options.enabled) {
        clearRunningSidebarHighlight();
        for (const [key, entry] of roots) {
          try { entry.root.unmount(); } catch {}
          entry.mount.remove();
          roots.delete(key);
        }
        return;
      }

      syncRunningSidebarHighlight(null, true);

      const composerRingSig = (d, cid) => {
        if (!d?.conversationId) return `${cid || ''}|none|${options.contextRing ? 1 : 0}|${options.speedStats ? 1 : 0}|${options.overviewQuota ? 1 : 0}|${options.language}`;
        const cw = d.contextWindow || {}, tel = d.telemetry || {};
        const lastReq = Array.isArray(d.requests) ? d.requests.at(-1) : null;
        return [
          cid || '',
          d.conversationId,
          cw.usedTokens ?? '', cw.maxTokens ?? '', cw.usedPercent ?? '',
          cw.compactedPending ? 1 : 0, cw.compactions || 0,
          cw.inputTokens ?? '', cw.cacheReadTokens ?? '',
          Array.isArray(cw.categories) ? cw.categories.length : 0,
          Array.isArray(cw.models) ? cw.models.length : 0,
          tel.turnCount ?? '', tel.stepCount ?? '', tel.totalTokens ?? '',
          tel.requestCount ?? '', tel.errorCount ?? '', tel.toolCount ?? '',
          tel.tps ?? '', tel.peakTps ?? '', tel.latestTps ?? '', tel.cacheHitPercent ?? '',
          d.costUsd ?? '',
          lastReq?.id || '', lastReq?.timestampMs || '',
          options.contextRing ? 1 : 0, options.speedStats ? 1 : 0, options.overviewQuota ? 1 : 0, options.language
        ].join('|');
      };

      mountedComposerIds.clear();
      for (const model of document.querySelectorAll('[data-testid="model-selector-trigger"]')) {
        const card = model.closest('.surface-composer-card');
        if (!card) continue;
        const cid = composerConversationId(model, card);
        if (cid) mountedComposerIds.add(cid);
        const composerData = stateForConversation(cid);
        if (cid && cid !== activeId && !composerData) prefetchConversation(cid);
        let anchor = modelFlexAnchors.get(model);
        if (!anchor || !anchor.isConnected || !anchor.parentElement) {
          anchor = model;
          while (anchor.parentElement && getComputedStyle(anchor.parentElement).display !== 'flex') anchor = anchor.parentElement;
          modelFlexAnchors.set(model, anchor);
        }
        renderRoot(
          model,
          anchor.parentElement,
          anchor.nextSibling,
          model,
          h(NativeEntry, { data: composerData, conversationId: cid }),
          'ring',
          composerRingSig(composerData, cid)
        );
        if (options.composerWorkingBeam) {
          let haloKey = haloKeys.get(card);
          if (!haloKey) { haloKey = Symbol('halo'); haloKeys.set(card, haloKey); }
          const label = (model.textContent || '').trim();
          const running = Boolean(composerData?.turns?.at(-1)?.status === 'running');
          const haloSig = `${cid}|${label}|${running ? 1 : 0}|${options.composerWorkingBeam ? 1 : 0}|${options.composerWorkingBeamPalette || ''}`;
          renderRoot(
            haloKey,
            card,
            card.firstChild,
            card,
            h(ComposerHalo, { frame: card, modelLabel: label, conversationId: cid, running }),
            'quota-halo',
            haloSig
          );
        }
      }
    }

    let refreshQueued = false, lastRunningConvId = '', lastStateFetchedAt = 0;
    const stateValueSig = r => {
      if (!r || typeof r !== 'object') return '';
      const cw = r.contextWindow || {}, tel = r.telemetry || {}, prog = r.progress || {};
      const turns = Array.isArray(r.turns) ? r.turns : [];
      const lastTurn = turns.at(-1) || null;
      const lastReq = Array.isArray(r.requests) ? r.requests.at(-1) : null;
      return [
        r.conversationId || '', r.modelName || '', r.costUsd ?? '',
        cw.usedTokens ?? '', cw.maxTokens ?? '', cw.usedPercent ?? '',
        cw.compactedPending ? 1 : 0, cw.compactions || 0,
        cw.inputTokens ?? '', cw.cacheReadTokens ?? '',
        tel.turnCount ?? '', tel.stepCount ?? '', tel.totalTokens ?? '',
        tel.requestCount ?? '', tel.errorCount ?? '', tel.toolCount ?? '',
        tel.tps ?? '', tel.peakTps ?? '', tel.latestTps ?? '', tel.cacheHitPercent ?? '',
        prog.status || '', prog.phase || '', prog.phaseDetail || '', prog.toolCount ?? '',
        turns.length,
        lastTurn ? `${lastTurn.turnNumber}|${lastTurn.status}|${lastTurn.stepIndexStart}|${lastTurn.stepIndexEnd}|${lastTurn.durationMs ?? ''}|${lastTurn.completedAtIso || ''}` : '',
        lastReq?.id || '', lastReq?.timestampMs || '',
        Array.isArray(r.errors) ? r.errors.length : 0
      ].join('|');
    };

    async function refresh(fromInterval = false) {
      if (disposed) return;
      if (busy) { if (!fromInterval) refreshQueued = true; return; }
      busy = true;
      const id = currentId();
      try {
        if (!settingsLoaded) {
          options = normalizeRuntimeOptions(await request('settings.get'));
          settingsLoaded = true;
          mount();
          emit();
        }
        if (!options.enabled) return;
        const switchedId = id !== lastId;
        if (switchedId) {
          state = id ? (stateCache.get(id) || null) : null;
          lastId = id;
          lastStateFetchedAt = 0;
          mount();
        }
        const execution = id ? adapter.executionState?.(id) : null;
        const isNowRunning = Boolean(id && execution?.conversationId === id && isExecActive(execution));
        const wasRunning = Boolean(lastRunningConvId && lastRunningConvId === id);
        const turnJustFinished = Boolean(wasRunning && execution?.conversationId === id && !isNowRunning);
        if (isNowRunning) lastRunningConvId = id;
        else if (wasRunning) lastRunningConvId = '';
        if (isNowRunning !== wasRunning) emit();

        const nowMs = Date.now();
        const isPageVisible = typeof document?.visibilityState !== 'string' || document.visibilityState !== 'hidden';
        const canRetryFail = !lastAccountFailAt || nowMs - lastAccountFailAt > ACCOUNT_FAIL_BACKOFF_MS;
        if (turnJustFinished && nowMs - lastForceAccountAt > TURN_FINISH_FORCE_MIN_GAP_MS) {
          void refreshAccount(true).catch(() => {});
        } else if (canRetryFail && nowMs - lastAccountAt > ACCOUNT_POLL_MS) {
          const shouldForce = Boolean(isPageVisible && lastAccountAt > 0 && nowMs - lastForceAccountAt >= ACCOUNT_FORCE_POLL_MS);
          void refreshAccount(shouldForce).catch(() => {});
        }

        syncRunningSidebarHighlight(execution);
        if (fromInterval && !switchedId && !isNowRunning && !wasRunning && !turnJustFinished && id && state?.conversationId === id && lastStateFetchedAt > 0 && nowMs - lastStateFetchedAt < 6000) {
          return;
        }
        const extraIds = [...new Set(
          [...document.querySelectorAll('[data-testid="model-selector-trigger"]')]
            .map(el => {
              const card = el.closest('.surface-composer-card');
              return card ? composerConversationId(el, card) : '';
            })
            .filter(cid => cid && cid !== id)
        )].slice(0, 4);
        if (!id && !extraIds.length) return;
        const [mainReply, ...extraReplies] = await Promise.all([
          id ? request('state', { conversationId: id, execution }) : Promise.resolve(null),
          ...extraIds.map(extraId => request('state', { conversationId: extraId }).then(reply => ({ extraId, reply })).catch(() => null))
        ]);
        let updatedAny = false;
        for (const item of extraReplies) {
          if (item?.reply) {
            const prevExtra = stateCache.get(item.extraId);
            const changed = !prevExtra || stateValueSig(prevExtra) !== stateValueSig(item.reply);
            rememberState(item.extraId, item.reply);
            if (changed) updatedAny = true;
          }
        }
        if (id && mainReply) {
          const prevMain = (state?.conversationId === id ? state : null) || stateCache.get(id);
          const mainChanged = !prevMain || stateValueSig(prevMain) !== stateValueSig(mainReply);
          let settingsChanged = false;
          if (mainReply.settings && typeof mainReply.settings === 'object') {
            const merged = normalizeRuntimeOptions(mainReply.settings);
            for (const k of Object.keys(merged)) {
              if (options[k] !== merged[k]) { settingsChanged = true; break; }
            }
            if (settingsChanged) options = merged;
          }
          rememberState(id, mainReply);
          if (id === currentId()) {
            const switchedToMain = state?.conversationId !== mainReply.conversationId;
            if (switchedToMain || mainChanged || !state) {
              state = mainReply;
              lastConversation = mainReply;
              updatedAny = true;
            } else if (settingsChanged) {
              updatedAny = true;
            }
          }
        }
        lastStateFetchedAt = Date.now();
        if (updatedAny) {
          if (isUserInteracting()) pendingDeferredMount = true;
          else mount();
          emit();
        }
      } catch {
        // 宿主瞬时重连期间保留上一次确认的数据
      } finally {
        busy = false;
        if (refreshQueued && !disposed) { refreshQueued = false; void refresh(); }
      }
    }

    let mountTimer, touchReleaseTimer, scrollReleaseTimer;
    let pendingDeferredMount = false, touchDragging = false, scrollActive = false, imeComposing = false;
    const isUserInteracting = () => touchDragging || scrollActive || imeComposing;
    const scheduleMount = (delay = 80) => {
      if (disposed) return;
      if (isUserInteracting()) { pendingDeferredMount = true; return; }
      if (mountTimer) return;
      mountTimer = setTimeout(() => {
        mountTimer = null;
        if (disposed) return;
        if (isUserInteracting()) { pendingDeferredMount = true; return; }
        pendingDeferredMount = false;
        mount();
      }, delay);
    };
    const flushDeferredMount = () => {
      if (pendingDeferredMount && !isUserInteracting() && !disposed) {
        pendingDeferredMount = false;
        scheduleMount(40);
      }
    };

    if (typeof document.addEventListener === 'function') {
      const passiveOpts = { capture: true, passive: true, signal: signalController.signal };
      const onTouchActive = () => {
        touchDragging = true;
        clearTimeout(touchReleaseTimer);
        touchReleaseTimer = setTimeout(() => { touchDragging = false; flushDeferredMount(); }, 600);
      };
      const onTouchEnd = () => {
        clearTimeout(touchReleaseTimer);
        touchReleaseTimer = setTimeout(() => { touchDragging = false; flushDeferredMount(); }, 180);
      };
      const onScrollActive = () => {
        scrollActive = true;
        clearTimeout(scrollReleaseTimer);
        scrollReleaseTimer = setTimeout(() => { scrollActive = false; flushDeferredMount(); }, 220);
      };
      document.addEventListener('touchstart', onTouchActive, passiveOpts);
      document.addEventListener('touchmove', onTouchActive, passiveOpts);
      document.addEventListener('touchend', onTouchEnd, passiveOpts);
      document.addEventListener('touchcancel', onTouchEnd, passiveOpts);
      document.addEventListener('wheel', onScrollActive, passiveOpts);
      document.addEventListener('scroll', onScrollActive, passiveOpts);
      document.addEventListener('compositionstart', () => { imeComposing = true; }, passiveOpts);
      document.addEventListener('compositionend', () => { imeComposing = false; flushDeferredMount(); }, passiveOpts);
    }

    const OBSERVER_IGNORE_SELECTOR = '[data-agy-powertools-root],[contenteditable],[data-markdown-root],[data-testid="planner-response-text"],[data-testid="agy-context-popup"],[data-testid="agy-stats-popup"],.react-tooltip,.pt-tip-pop';
    const observer = new MutationObserver(records => {
      if (records.every(record => record.target?.closest?.(OBSERVER_IGNORE_SELECTOR))) return;
      scheduleMount(80);
    });
    observer.observe(document.body, { childList: true, subtree: true });

    let lastPeriodicRpcAt = 0;
    const periodicRefresh = () => {
      if (disposed) return;
      if (typeof document?.visibilityState === 'string' && document.visibilityState === 'hidden') return;
      if (isUserInteracting()) return;
      syncRunningSidebarHighlight(null, false);
      const justFinished = sampleLiveStreamSpeed();
      if (busy) return;
      const now = Date.now();
      const running = Boolean(lastRunningConvId || liveStreamSpeedMap.size > 0 || isTurnRunning());
      const minGap = running ? 1500 : 2000;
      if (!justFinished && now - lastPeriodicRpcAt < minGap) return;
      lastPeriodicRpcAt = now;
      void refresh(true);
    };
    const timer = setInterval(periodicRefresh, 400);

    globalThis.__agyPowertools = {
      version,
      get status() {
        const expectedRings = (options.enabled && options.contextRing)
          ? [...document.querySelectorAll('[data-testid="model-selector-trigger"]')].filter(el => {
              const card = el.closest('.surface-composer-card');
              if (!card) return false;
              const cid = composerConversationId(el, card);
              return Boolean(stateForConversation(cid)?.conversationId);
            }).length
          : 0;
        const actualRings = document.querySelectorAll('[data-testid="agy-context-ring-trigger"]').length;
        const healthy = !disposed && !renderError && (!expectedRings || actualRings === expectedRings);
        return {
          conversationId: state?.conversationId || '',
          mounted: [...roots.values()].filter(r => r.kind === 'ring' && r.mount.isConnected).length,
          healthy,
          nativeComponents: true,
          composerQuota: !!document.querySelector('[data-testid="agy-composer-quota"]'),
          error: renderError || undefined
        };
      },
      get settings() { return { ...options }; },
      get account() { return account; },
      get accountFetchedAt() { return accountFetchedAt || null; },
      get lastConversation() { return lastConversation; },
      dispose() {
        disposed = true;
        touchDragging = false; scrollActive = false; imeComposing = false; pendingDeferredMount = false;
        signalController.abort();
        stopBeforeNavigate?.();
        stopResolvedNavigation?.();
        observer.disconnect();
        clearInterval(timer);
        clearTimeout(mountTimer);
        clearTimeout(touchReleaseTimer);
        clearTimeout(scrollReleaseTimer);
        stateCache.clear();
        for (const entry of roots.values()) {
          try { entry.root.unmount(); } catch {}
          entry.mount.remove();
        }
        roots.clear();
        clearRunningSidebarHighlight();
        mountedComposerIds.clear();
        liveStreamSpeedMap.clear();
        liveSpeedListeners.clear();
        getLocalizer()?.dispose?.();
        adapter.dispose?.();
        densityStyle.remove();
        listeners.clear();
        for (const entry of pending.values()) { clearTimeout(entry.timer); entry.reject(new Error('已断开')); }
        pending.clear();
        delete globalThis.__agyPowertools;
        delete globalThis.__agyPowertoolsReceive;
      }
    };

    mount();
    void refresh();
  }
})();
