// SmartPC Manager —— 云端协议联调用测试服务端（零依赖，仅用 Node 内置模块）
//
// 用法：
//   node tools/cloud-test-server.js [端口，默认 8080]
//
// 客户端在「云端控制」页把服务地址填成 http://127.0.0.1:8080、通信模式选「轮询」，
// 点「连接」即可。服务端会把收到的 hello / status / result 打印出来。
//
// 管理接口（用 curl 或 Invoke-RestMethod 调用）：
//   POST /admin/queue   下发一条远程指令，body 为 { module, command, args } 或完整信封
//   GET  /admin/log     取回收到的所有消息（JSON）
//   POST /admin/clear   清空日志与待发队列

const http = require('http');
const port = Number(process.argv[2] || 8080);

const pending = [];   // 待下发的 command 信封
const received = [];  // 收到的所有消息

function log(...args) {
  console.log(new Date().toISOString(), ...args);
}

function makeEnvelope(deviceId, payload) {
  return {
    type: 'command',
    id: 'cmd-' + Date.now() + '-' + Math.floor(Math.random() * 100000),
    ts: Math.floor(Date.now() / 1000),
    deviceId: deviceId,
    payload: payload
  };
}

const server = http.createServer((req, res) => {
  let body = '';
  req.on('data', (chunk) => { body += chunk; });
  req.on('end', () => {
    const u = new URL(req.url, 'http://127.0.0.1');
    const path = u.pathname;
    const apiKey = req.headers['x-api-key'] || '';

    let json = null;
    if (body) {
      try { json = JSON.parse(body); } catch { json = { _raw: body.slice(0, 500) }; }
    }

    // ---------- 管理接口 ----------
    if (path === '/admin/queue' && req.method === 'POST') {
      const payload = json && json.payload ? json.payload : json;
      const deviceId = (json && json.deviceId) || (received.find((m) => m.deviceId) || {}).deviceId || '';
      const env = makeEnvelope(deviceId, {
        module: payload.module,
        command: payload.command,
        args: payload.args ?? null
      });
      pending.push(env);
      log('已入队指令', env.id, payload.module + '/' + payload.command);
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify(env));
      return;
    }

    if (path === '/admin/log') {
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify(received, null, 2));
      return;
    }

    if (path === '/admin/clear') {
      pending.length = 0;
      received.length = 0;
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end('{"ok":true}');
      return;
    }

    // ---------- 设备接口 ----------
    const isDevice = path.startsWith('/api/v1/devices/');
    if (isDevice) {
      log(`${req.method} ${path}${u.search}  apiKey=${apiKey || '-'}`);

      if (json && json.type) {
        received.push(json);
        const p = json.payload || {};
        if (json.type === 'hello') {
          log('  hello:', JSON.stringify(p));
        } else if (json.type === 'status') {
          log(`  status: cpu=${p.cpuPercent}% mem=${p.memoryPercent}% disk=${p.diskUsedPercent}% busy=${p.diskBusyPercent} procs=${p.processCount}`);
        } else if (json.type === 'result') {
          log(`  result: id=${json.id} success=${p.success} message=${p.message}`);
        } else {
          log(`  ${json.type}:`, JSON.stringify(p).slice(0, 300));
        }
      }

      if (path.endsWith('/commands')) {
        const cmd = pending.shift();
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(cmd ? JSON.stringify(cmd) : '');   // 空响应体 = 暂无指令
        return;
      }

      // hello / status / results 一律回 200
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end('{}');
      return;
    }

    res.writeHead(404, { 'Content-Type': 'application/json' });
    res.end('{"error":"not found"}');
  });
});

server.listen(port, '127.0.0.1', () => {
  log(`SmartPC 云端测试服务端已启动：http://127.0.0.1:${port}`);
  log('管理接口：POST /admin/queue   GET /admin/log   POST /admin/clear');
});
