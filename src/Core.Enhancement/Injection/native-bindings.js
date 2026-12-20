(() => {
  // 全可选、零抛错探测器：核心增强功能已完全改用纯原生 React 与 Fiber Context 遍历实现，
  // 不再硬绑定客户端内部混淆组件或函数，任何客户端版本下都保证 0ms 同步返回且永不抛异常。
  globalThis.__agyResolveNativeBindings = function resolveNativeBindings(declaredNames = []) {
    const names = {};
    const isReactLike = value => {
      try {
        return Boolean(
          value &&
          (typeof value === 'object' || typeof value === 'function') &&
          typeof value.createElement === 'function' &&
          value.Fragment != null
        );
      } catch {
        return false;
      }
    };

    let reactObj = isReactLike(globalThis.React) ? globalThis.React : null;
    let reactName = reactObj ? 'React' : '';

    if (!reactObj) {
      const seen = new Set();
      const probe = (name, value) => {
        if (reactObj || !name || seen.has(name)) return;
        seen.add(name);
        if (isReactLike(value)) {
          reactObj = value;
          reactName = name;
        }
      };

      for (const bag of [globalThis.__agyScopeOriginals, globalThis.__agyScopeExports]) {
        if (bag && typeof bag === 'object') {
          try {
            for (const name of Object.keys(bag)) probe(name, bag[name]);
          } catch {}
        }
      }

      if (!reactObj) {
        try {
          for (const [name, desc] of Object.entries(Object.getOwnPropertyDescriptors(globalThis))) {
            if ('value' in desc) probe(name, desc.value);
            if (reactObj) break;
          }
        } catch {}
      }

      if (!reactObj && Array.isArray(declaredNames)) {
        for (const name of declaredNames) {
          if (typeof name === 'string' && /^[A-Za-z_$][\w$]*$/.test(name) && !seen.has(name)) {
            try {
              probe(name, (0, eval)(name));
            } catch {}
            if (reactObj) break;
          }
        }
      }
    }

    if (reactName) names.React = reactName;
    const bindings = { B: reactObj || null, names };
    return { bindings, names };
  };
})();
