// Antigravity 客户端界面的"替身"：不用重启正在运行的客户端，就能演练一遍注入。
//
// 做三件事：
//   1. 用一个一次性的自签名 https 端口提供客户端自己的界面（index.html、/main.js 等静态文件，
//      只读地取自客户端的本地 https 服务）；其余请求（接口调用）一律回 401，不会到达客户端后端。
//   2. 用一次性的无头 Chrome 配置目录载入这个地址，并打开远程调试（端口自动分配，和真实客户端一样
//      会写出 DevToolsActivePort 文件）。外网域名全部解析失败，页面无法向外发送任何东西。
//   3. 一直运行到父进程让它停止（标准输入关闭或收到 SIGTERM），然后结束 Chrome。
//
// 用法：node standin.js <key.pem> <cert.pem> <standinPort> <profileDir> <upstreamPort> <chrome.exe> [userAgent]
const https = require('https');
const fs = require('fs');
const { spawn } = require('child_process');

const [keyPath, certificatePath, standinPortText, profileDir, upstreamPortText, chromePath, userAgent] = process.argv.slice(2);
const standinPort = Number(standinPortText);
const upstreamPort = Number(upstreamPortText);

const staticPattern = /\.(js|mjs|css|html|map|wasm|woff2?|ttf|svg|png|jpe?g|gif|webp|ico|txt)(\?|$)/;
let staticHits = 0;
let blocked = 0;

const server = https.createServer(
  { key: fs.readFileSync(keyPath), cert: fs.readFileSync(certificatePath) },
  (request, response) => {
    const url = new URL(request.url, 'https://127.0.0.1');
    const isStatic = request.method === 'GET' && (url.pathname === '/' || staticPattern.test(url.pathname));
    if (!isStatic) {
      blocked++;
      response.writeHead(401, { 'content-type': 'application/json' });
      response.end('{"error":"unauthorized"}');
      return;
    }
    staticHits++;
    const upstream = https.request({
      host: '127.0.0.1',
      port: upstreamPort,
      method: 'GET',
      path: url.pathname + url.search,
      rejectUnauthorized: false,
      headers: { accept: request.headers.accept || '*/*' },
    }, (up) => {
      response.writeHead(up.statusCode || 502, { 'content-type': up.headers['content-type'] || 'application/octet-stream' });
      up.pipe(response);
    });
    upstream.on('error', () => {
      response.writeHead(502);
      response.end();
    });
    upstream.end();
  },
);

let chrome;
function shutdown() {
  try { chrome && chrome.kill(); } catch { /* 已经退出 */ }
  try { server.close(); } catch { /* 已经关闭 */ }
  process.exit(0);
}
process.on('SIGTERM', shutdown);
process.on('SIGINT', shutdown);
process.stdin.on('end', shutdown);
process.stdin.resume();

server.listen(standinPort, '127.0.0.1', () => {
  const arguments_ = [
    '--headless=new',
    '--remote-debugging-port=0',
    `--user-data-dir=${profileDir}`,
    '--ignore-certificate-errors',
    '--no-first-run',
    '--no-default-browser-check',
    '--disable-gpu',
    '--disable-extensions',
    '--disable-sync',
    '--disable-background-networking',
    '--disable-component-update',
    '--disable-default-apps',
    '--mute-audio',
    '--window-size=1400,900',
    '--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1, EXCLUDE localhost',
  ];
  if (userAgent) arguments_.push(`--user-agent=${userAgent}`);
  chrome = spawn(chromePath, [...arguments_, `https://127.0.0.1:${standinPort}/`], { stdio: 'ignore' });
  process.stdout.write('READY\n');
});

// 每 5 秒报一次数，方便从测试输出里看出页面都做了什么
setInterval(() => {
  process.stdout.write(`STATS static=${staticHits} blocked=${blocked}\n`);
}, 5000).unref();
