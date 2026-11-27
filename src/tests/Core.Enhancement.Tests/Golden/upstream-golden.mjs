// 生成"对照样本"：用上游 agy-powertools 的原始模块解析本机真实会话，把结果写成 JSON，
// 供 C# 移植版的差分测试比较。样本包含对话内容，只能放在不入库的目录（仓库根目录的 .local/）。
//
// 用法：
//   node upstream-golden.mjs <上游 lib 目录> <Antigravity 数据目录> <输出目录>
// 例：
//   node upstream-golden.mjs ../../reference-projects/agy-powertools/lib "%USERPROFILE%/.gemini/antigravity" ../../.local/golden
// 然后设置环境变量 AGY_GOLDEN_DIR=<输出目录> 运行 Core.Enhancement.Tests。
//
// 请在仓库之外的目录（或测试项目目录）下运行，不要在上游仓库目录里运行本脚本。

import { existsSync, mkdirSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

const [libDir, appDataDir, outDir] = process.argv.slice(2);
if (!libDir || !appDataDir || !outDir) {
  console.error('用法: node upstream-golden.mjs <上游 lib 目录> <Antigravity 数据目录> <输出目录>');
  process.exit(2);
}

const load = name => import(pathToFileURL(join(libDir, name)).href);
const parser = await load('session-parser.mjs');
const analytics = await load('analytics.mjs');
const pricing = await load('pricing.mjs');
const quota = await load('quota.mjs');
const subagents = await load('subagents.mjs');
const search = await load('transcript-search.mjs');

mkdirSync(outDir, { recursive: true });
const validId = /^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$/;
const brain = join(appDataDir, 'brain');
const ids = existsSync(brain)
  ? readdirSync(brain, { withFileTypes: true })
      .filter(entry => entry.isDirectory() && validId.test(entry.name))
      .map(entry => entry.name)
      .filter(id => existsSync(join(brain, id, '.system_generated', 'logs', 'transcript.jsonl')))
  : [];

const failures = [];
const requestCount = {};
for (const id of ids) {
  try {
    const data = parser.parseSessionData(id, { includeSessions: false, strict: true, appDataDir });
    writeFileSync(join(outDir, `${id}.state.json`), JSON.stringify(data));
    requestCount[id] = data.requests.length;
    const rates = pricing.createPricingStore(join(outDir, '_pricing')).get().rates;
    const summary = subagents.summarizeSubagentSession(data, rates, { pricingMode: 'standard' });
    if (summary) writeFileSync(join(outDir, `${id}.subagent.json`), JSON.stringify(summary));
  } catch (error) {
    failures.push({ id, error: String(error && error.stack || error) });
  }
}

const sessions = parser.listRecentConversations({ appDataDir });
writeFileSync(join(outDir, '_sessions.json'), JSON.stringify(sessions));
writeFileSync(join(outDir, '_dashboard.json'), JSON.stringify(analytics.usageDashboard(appDataDir, { force: true })));

// 额度容量估算：固定一组额度快照和固定时钟，保证样本可重复。
// 样本目录每次清空重来，两个账号范围共用同一个跟踪器（与真实使用一致：状态会延续）。
const samplesDirectory = join(outDir, '_quota');
rmSync(samplesDirectory, { recursive: true, force: true });
const tracker = quota.createQuotaTracker(samplesDirectory);
const dashboard = analytics.usageDashboard(appDataDir, { force: true });
const rates = pricing.createPricingStore(join(outDir, '_pricing')).get().rates;
const now = Date.now();
const snapshotAt = now - 1000 * 60 * 60 * 20;
const laterAt = snapshotAt + 1000 * 60 * 30;
const quotaRuns = [];
for (const scope of ['', 'someone@example.com']) {
  const groups = [
    { displayName: 'Gemini', buckets: [{ bucketId: 'gemini-5h', window: '5h', remainingFraction: 0.82, resetTimeMs: snapshotAt + 1000 * 60 * 60 * 3 }] },
    { displayName: 'Gemini', buckets: [{ bucketId: 'gemini-weekly', window: 'weekly', remainingFraction: 0.64, resetTimeMs: snapshotAt + 1000 * 60 * 60 * 24 * 4 }] },
    { displayName: 'Claude', buckets: [{ bucketId: 'claude-5h', window: '5h', remainingFraction: 1, resetTimeMs: null }] }
  ];
  const first = tracker.observe(groups, dashboard.requests, rates, snapshotAt, scope, { pricingMode: 'promo' });
  const later = tracker.observe(
    groups.map(group => ({ ...group, buckets: group.buckets.map(bucket => ({ ...bucket, remainingFraction: Math.max(0, bucket.remainingFraction - 0.2) })) })),
    dashboard.requests, rates, laterAt, scope, { pricingMode: 'promo' });
  quotaRuns.push({ scope, first, later, samples: tracker.samples(scope, laterAt), timeline: tracker.timeline() });
}
writeFileSync(join(outDir, '_quota.json'), JSON.stringify({ now, snapshotAt, laterAt, runs: quotaRuns }));

// 会话全文搜索
const searchable = ids.filter(id => (requestCount[id] || 0) > 0).slice(0, 12);
if (searchable.length) {
  const firstId = searchable[0];
  const parsed = JSON.parse(JSON.stringify(parser.parseSessionData(firstId, { includeSessions: false, strict: true, appDataDir })));
  const prompt = parsed.turns?.[0]?.prompt || '';
  const needle = (prompt.split(/\s+/).find(word => word.length >= 4) || 'the').slice(0, 12);
  writeFileSync(join(outDir, '_search.json'), JSON.stringify({
    query: needle,
    ids: searchable,
    scoped: search.searchTranscripts(needle, { appDataDir, conversationIds: searchable, scope: 'all' }),
    codeOnly: search.searchTranscripts(needle, { appDataDir, conversationIds: searchable, scope: 'code' }),
    missing: search.searchTranscripts('zz-no-such-needle-9911', { appDataDir, conversationIds: searchable })
  }));
}

writeFileSync(join(outDir, '_index.json'), JSON.stringify({ ids, requestCount, failures, generatedAt: new Date().toISOString() }));
console.log(JSON.stringify({ conversations: ids.length, sessions: sessions.length, failures: failures.length }));
for (const failure of failures) console.error(failure.id, failure.error);
