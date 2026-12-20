(() => {
  const version='2.18.0';
  if(globalThis.__agyNativeAdapter?.version===version&&globalThis.__agyNativeAdapter.active)return;
  globalThis.__agyNativeAdapter?.dispose?.();
  let disposed=false;

  const COMPOSER_SELECTOR='[data-testid="agent-input-box"],.surface-composer-card,[aria-label="Message input"],[aria-label="消息输入"],[aria-label="訊息輸入"],[data-agy-original-aria-label="Message input"]';

  const fiber = element => {
    if (!element || typeof element !== 'object') return null;
    const key = Object.keys(element).find(k => k.startsWith('__reactFiber$'));
    return key ? element[key] : null;
  };

  function providers(element) {
    const result = [];
    for (let node = fiber(element); node; node = node.return) {
      if (node.tag === 10 && node.memoizedProps?.value !== undefined) {
        result.push({ type: node.type, value: node.memoizedProps.value });
      }
    }
    return result;
  }

  const pageSource = () =>
    document.querySelector('[data-testid="agent-input-box"]')
    || document.querySelector('.surface-composer-card')
    || document.querySelector('[data-testid="model-selector-trigger"]')
    || document.querySelector(COMPOSER_SELECTOR)
    || document.querySelector('a[href="/customizations"]')
    || document.querySelector('#root')?.firstElementChild
    || document.body?.firstElementChild;

  function service(source) {
    const entry = providers(source || pageSource()).find(p => typeof p.value?.forkConversation === 'function' || typeof p.value?.retrieveUserQuotaSummary === 'function');
    if (!entry) throw new Error('Antigravity conversation service is unavailable');
    return entry.value;
  }

  function wrap(child, element) {
    const R = (typeof B !== 'undefined' && B) || globalThis.React;
    if (!R?.createElement) return child;
    return providers(element).reduce((tree, p) => R.createElement(p.type, { value: p.value }, tree), child);
  }

  const store = () => providers(pageSource()).map(p => p.value?.store).find(s => s?.getState && s?.dispatch);
  const router = () => providers(pageSource()).map(p => p.value).find(v => typeof v?.navigate === 'function' && typeof v?.buildRouteTree === 'function');

  const cloudCodeService = source => {
    const list = providers(source || pageSource());
    return list.find(p => typeof p.value?.core?.cloudCodeService?.retrieveUserQuotaSummary === 'function')?.value?.core?.cloudCodeService
      || list.find(p => typeof p.value?.cloudCodeService?.retrieveUserQuotaSummary === 'function')?.value?.cloudCodeService
      || null;
  };

  async function retrieveUserQuotaSummary(opts = {}) {
    const forceRefresh = Boolean(opts?.forceRefresh);
    let legacySvc = null;
    try { legacySvc = service(); } catch {}
    if (typeof legacySvc?.retrieveUserQuotaSummary === 'function') {
      return legacySvc.retrieveUserQuotaSummary(forceRefresh ? { forceRefresh: true } : {});
    }
    const ccs = cloudCodeService();
    if (typeof ccs?.retrieveUserQuotaSummary === 'function') {
      return ccs.retrieveUserQuotaSummary(forceRefresh);
    }
    const mqData = store()?.getState?.()?.modelQuotaApi?.queries?.all?.data;
    if (mqData && Array.isArray(mqData.groups) && mqData.groups.length) {
      return { response: mqData };
    }
    throw new Error('Antigravity quota service is unavailable');
  }

  function capabilities() {
    const p = providers(pageSource());
    const s = store()?.getState?.();
    const context = p.find(item => item.value?.cascadeContext)?.value;
    const model = context?.cascadeContext?.state?.selectedModel;
    return {
      email: s?.userStatus?.email || '',
      name: s?.userStatus?.name || '',
      avatarUrl: s?.userStatus?.profilePictureUrl || '',
      subscription: globalThis.__agyDashboard?.subscriptionIdentity?.(s?.userStatus?.userTier),
      plan: s?.userStatus?.userTier?.name || '',
      planId: s?.userStatus?.userTier?.id || '',
      models: s?.userStatus?.cascadeModelConfigData?.clientModelConfigs?.map(m => ({ label: m.label, modelId: m.modelId })) || [],
      model: model?.label || '',
      contextOptions: model?.contextWindowOptions || [],
      contextSelectionEnabled: !!p.find(item => item.value?.getCache && item.value?.featureNames)?.value?.get?.('contextWindowSelector')?.enabled
    };
  }

  const tokenEstimateCache = new Map();
  function estimateTextTokensCached(cacheKey, str) {
    if (typeof str !== 'string' || !str.length) return 0;
    const len = str.length;
    const first = str.charCodeAt(0);
    const last = str.charCodeAt(len - 1);
    const prev = tokenEstimateCache.get(cacheKey);
    if (prev && prev.len === len && prev.first === first && prev.last === last && prev.str === str) return prev.tokens;
    let cjk = 0, start = 0;
    if (prev && len > prev.len && prev.first === first && str.charCodeAt(prev.len - 1) === prev.last && str.startsWith(prev.str)) {
      cjk = prev.cjk;
      start = prev.len;
    }
    for (let i = start; i < len; i++) {
      const c = str.charCodeAt(i);
      if ((c >= 0x4e00 && c <= 0x9fff) || (c >= 0x3400 && c <= 0x4dbf) || (c >= 0x3000 && c <= 0x303f) || (c >= 0xff00 && c <= 0xffef)) cjk++;
    }
    const tokens = cjk * 0.72 + (len - cjk) / 3.8;
    if (tokenEstimateCache.size > 64) tokenEstimateCache.clear();
    tokenEstimateCache.set(cacheKey, { str, len, first, last, cjk, tokens });
    return tokens;
  }

  function subagents(conversationId = '') {
    if (!conversationId) return [];
    const summaries = store()?.getState?.()?.trajectorySummaries?.summaries;
    if (!summaries || typeof summaries !== 'object') return [];
    const byId = new Map(Object.entries(summaries));
    const belongs = id => {
      let cur = id;
      for (let depth = 0; depth < 8 && cur; depth++) {
        const item = byId.get(cur);
        const meta = item?.trajectoryMetadata;
        const parent = meta?.parentConversationId || item?.parentConversationId || '';
        const root = meta?.rootConversationId || '';
        if (parent === conversationId || root === conversationId) return true;
        if (!parent || parent === cur) break;
        cur = parent;
      }
      return false;
    };
    const out = [];
    for (const [id, entry] of byId) {
      if (!entry || id === conversationId || !belongs(id)) continue;
      const meta = entry.trajectoryMetadata || {};
      const spec = meta.subagentSpec || {};
      const createdSec = Number(meta.createdAt?.seconds || entry.createdTime?.seconds || 0);
      const modifiedSec = Number(entry.lastModifiedTime?.seconds || 0);
      const status = entry.killed ? 'killed' : (entry.status === 2 || entry.status === 4) ? 'running' : entry.status === 3 ? 'stopping' : 'done';
      out.push({
        id,
        parentId: meta.parentConversationId || entry.parentConversationId || '',
        depth: Number(meta.nestingDepth || entry.nestingDepth || 1),
        typeName: String(spec.typeName || '').trim(),
        role: String(spec.role || '').trim(),
        title: String(spec.role || entry.summary || spec.typeName || 'Subagent').trim(),
        status,
        stepCount: Number(entry.stepCount || 0),
        createdAtMs: createdSec > 0 ? createdSec * 1000 : null,
        lastModifiedAtMs: modifiedSec > 0 ? modifiedSec * 1000 : null
      });
    }
    return out.sort((a, b) => (a.depth - b.depth) || ((a.createdAtMs || 0) - (b.createdAtMs || 0)) || a.id.localeCompare(b.id));
  }

  function executionState(conversationId) {
    if (!conversationId) return null;
    const inputs = typeof document?.querySelectorAll === 'function' ? [...document.querySelectorAll(COMPOSER_SELECTOR)] : [];
    let state = null;
    for (const el of inputs) {
      const candidate = providers(el).find(p => p.value?.cascadeContext)?.value?.cascadeContext?.state?.agentStateProvider?.getState?.();
      if (candidate?.conversationId === conversationId) { state = candidate; break; }
    }
    if (!state) {
      const fallback = providers(pageSource()).find(p => p.value?.cascadeContext)?.value?.cascadeContext?.state?.agentStateProvider?.getState?.();
      if (fallback?.conversationId === conversationId) state = fallback;
    }
    const turnStartStepIndex = state?.turns?.at(-1)?.startStepIndex;
    if (!state || !Number.isInteger(turnStartStepIndex)) return null;
    let live = null, isSystemTurn = false, userTurnStartStepIndex = null;
    try {
      const slice = state?.trajectorySlice;
      const steps = Array.isArray(slice?.stepsInSlice) ? slice.stepsInSlice : null;
      if (steps && steps.length) {
        const baseIdx = Number(slice?.stepsSlice?.startIndex || 0);
        const startStep = steps[turnStartStepIndex - baseIdx] || null;
        const startCase = String(startStep?.step?.case || '');
        if (startCase && startCase !== 'userInput') isSystemTurn = true;
        if (startCase === 'userInput') {
          userTurnStartStepIndex = turnStartStepIndex;
        } else if (Array.isArray(state?.turns)) {
          for (let i = state.turns.length - 1; i >= 0; i--) {
            const idx = state.turns[i]?.startStepIndex;
            if (!Number.isInteger(idx)) continue;
            const st = steps[idx - baseIdx];
            if (!st) break;
            if (st?.step?.case === 'userInput') { userTurnStartStepIndex = idx; break; }
          }
        }
        const turnTail = steps.filter((_, idx) => baseIdx + idx >= turnStartStepIndex);
        const last = turnTail.at(-1) || null;
        if (last) {
          const waiting = turnTail.some(s => s?.status === 9);
          const lastCase = String(last?.step?.case || '');
          const lastStatus = Number(last?.status || 0);
          const val = last?.step?.value || {};
          const toolCalls = Array.isArray(val.toolCalls) ? val.toolCalls : [];
          const toolName = String(last?.metadata?.toolCall?.name || toolCalls.at(-1)?.name || '').trim();
          const errObj = lastCase === 'errorMessage' ? (val.error || val) : null;
          const errorText = errObj ? String(errObj.userErrorMessage || errObj.shortError || errObj.message || '').trim().slice(0, 180) : '';
          const gens = Array.isArray(slice?.generatorMetadatasInSlice) ? slice.generatorMetadatasInSlice : [];
          const lastGen = gens.at(-1);
          const genError = lastGen?.error ? String(lastGen.error).trim().slice(0, 180) : '';
          const streamStepIndex = baseIdx + steps.length - 1;
          const cacheBase = `${conversationId}:${streamStepIndex}`;
          let streamTokens = 0;
          if (lastCase !== 'userInput') {
            streamTokens += estimateTextTokensCached(`${cacheBase}:th`, val.thinking);
            streamTokens += estimateTextTokensCached(`${cacheBase}:rs`, val.response);
            if (typeof val.modifiedResponse === 'string' && val.modifiedResponse !== val.response) {
              streamTokens += estimateTextTokensCached(`${cacheBase}:mr`, val.modifiedResponse);
            }
            for (let ti = 0; ti < toolCalls.length; ti++) {
              const tc = toolCalls[ti];
              if (typeof tc?.argumentsJson === 'string') streamTokens += estimateTextTokensCached(`${cacheBase}:tc:${ti}`, tc.argumentsJson);
              else if (typeof tc?.arguments === 'string') streamTokens += estimateTextTokensCached(`${cacheBase}:tc:${ti}`, tc.arguments);
            }
          }
          live = {
            waiting,
            lastCase,
            lastStatus,
            hasThinking: Boolean(typeof val.thinking === 'string' && val.thinking.trim()),
            hasResponse: Boolean(typeof val.response === 'string' && val.response.trim()),
            toolCallCount: toolCalls.length,
            toolName,
            errorText,
            genError,
            streamStepIndex,
            streamTokens: Math.round(streamTokens * 10) / 10
          };
        }
      }
    } catch {}
    const summary = store()?.getState?.()?.trajectorySummaries?.summaries?.[conversationId];
    const notFullyIdle = Boolean(summary?.notFullyIdle);
    const activeSubagents = subagents(conversationId)
      .filter(s => s.status === 'running' || s.status === 'stopping')
      .map(s => ({ title: s.title, status: s.status }));
    return {
      conversationId,
      status: state.status,
      turnStartStepIndex,
      terminationReason: state.executorMetadata?.terminationReason,
      ...(isSystemTurn ? { isSystemTurn: true } : {}),
      ...(Number.isInteger(userTurnStartStepIndex) && userTurnStartStepIndex !== turnStartStepIndex ? { userTurnStartStepIndex } : {}),
      ...(notFullyIdle ? { notFullyIdle: true } : {}),
      ...(activeSubagents.length ? { activeSubagents } : {}),
      ...(live ? { live } : {})
    };
  }

  function runningConversationIds() {
    const ids = new Set();
    const isTerminalReason = reason => reason === 2 || [1, 3, 6, 11].includes(reason);
    const isActiveSummary = summary => {
      if (!summary || summary.killed) return false;
      const st = summary.status;
      if (st === 2 || st === 4) return true;
      if (st === 1 && !isTerminalReason(summary.terminationReason) && Boolean(summary.notFullyIdle)) return true;
      return false;
    };
    const isActiveExec = exec => {
      if (!exec) return false;
      if (exec.status === 2 || exec.status === 4) return true;
      if (exec.status === 1 && !isTerminalReason(exec.terminationReason) && Boolean(exec.notFullyIdle || exec.activeSubagents?.length)) return true;
      return false;
    };
    try {
      const summaries = store()?.getState?.()?.trajectorySummaries?.summaries;
      if (summaries && typeof summaries === 'object') {
        for (const [cid, summary] of Object.entries(summaries)) {
          if (isActiveSummary(summary)) ids.add(cid);
        }
      }
    } catch {}
    try {
      const activeCid = location.pathname.match(/^\/c\/([^/]+)/)?.[1] || '';
      if (activeCid) {
        const exec = executionState(activeCid);
        if (exec) {
          if (isActiveExec(exec)) ids.add(activeCid);
          else ids.delete(activeCid);
        }
      }
    } catch {}
    return [...ids];
  }

  function composerCascadeId(element) {
    for (let n = fiber(element); n; n = n.return) {
      const p = n.memoizedProps;
      const id = p?.conversationId || p?.effectiveCascadeId || p?.cascadeId || p?.value?.cascadeId || p?.value?.cascadeContext?.cascadeId || p?.value?.cascadeContext?.state?.conversationId;
      if (typeof id === 'string' && id) return id;
    }
    return '';
  }

  globalThis.__agyNativeAdapter = {
    version,
    get active() { return !disposed; },
    fiber,
    providers,
    service,
    cloudCodeService,
    retrieveUserQuotaSummary,
    wrap,
    store,
    router,
    capabilities,
    executionState,
    runningConversationIds,
    subagents,
    composerCascadeId,
    dispose() {
      disposed = true;
      tokenEstimateCache.clear();
    }
  };
})();
