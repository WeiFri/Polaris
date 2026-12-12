// Polaris —— 云端协议联调用测试服务端（零依赖，仅用 Node 内置模块）
//
// 用法：
//   node tools/cloud-test-server.js [端口，默认 8080]
//
// 同时支持两种通信模式：
//   - WebSocket 长连接：ws://127.0.0.1:<端口>/ws/device   （握手头 X-Api-Key）
//   - HTTP 轮询：/api/v1/devices/{deviceId}/hello | commands | status | results | messages
//
// 两种模式共用同一套 JSON 信封 { type, id, ts, deviceId, payload }，
// 服务端会把收到的 hello / status / result / ping / pong 打印并存入日志。
//
// 管理接口（用 curl 或 Invoke-RestMethod 调用）：
//   POST /admin/queue   下发一条远程指令，body 为 { module, command, args } 或完整信封
//   POST /admin/ping    向所有 WebSocket 设备发一条 ping（验证客户端回 pong）
//   POST /admin/drop    断开所有 WebSocket 连接（验证客户端自动重连）
//   POST /admin/send    原样下发一段文本：{ text } 或 { size }（用于异常报文与超限测试）
//   GET  /admin/log     取回收到的所有消息（JSON）
//   GET  /admin/state   当前 WebSocket 连接数、待发队列长度与连接详情
//   POST /admin/clear   清空日志与待发队列
//
// WebSocket 握手与帧解析是手写的最小实现（RFC 6455 的服务端必需部分）：
// 只支持文本帧、分片、控制帧（close / ping / pong），足够联调，不用于生产。

const http = require('http');
const crypto = require('crypto');

const port = Number(process.argv[2] || 8080);
const WS_GUID = '258EAFA5-E914-47DA-95CA-C5AB0DC85B11';
const MAX_LOG = 5000;

const pending = [];   // 待下发的 command 信封（没有在线 WebSocket 设备时留给轮询）
const received = [];  // 收到的所有消息
const clients = new Set(); // WebSocket 连接

function log(...args) {
  console.log(new Date().toISOString(), ...args);
}

function now() {
  return Math.floor(Date.now() / 1000);
}

function newId(prefix) {
  return `${prefix}-${Date.now()}-${Math.floor(Math.random() * 100000)}`;
}

function makeEnvelope(deviceId, payload) {
  return {
    type: 'command',
    id: newId('cmd'),
    ts: now(),
    deviceId: deviceId || '',
    payload: payload
  };
}

function record(msg, transport) {
  msg._transport = transport;
  msg._receivedAt = new Date().toISOString();
  received.push(msg);
  if (received.length > MAX_LOG) received.splice(0, received.length - MAX_LOG);
}

function describe(msg) {
  const p = msg.payload || {};

  if (msg.type === 'hello') {
    log(`  hello: device=${msg.deviceId} name=${p.deviceName} version=${p.version} admin=${p.isAdmin} os=${p.os}`);
  } else if (msg.type === 'status') {
    log(`  status: cpu=${p.cpuPercent}% mem=${p.memoryPercent}% disk=${p.diskUsedPercent}% busy=${p.diskBusyPercent} procs=${p.processCount}`);
  } else if (msg.type === 'result') {
    log(`  result: id=${msg.id} success=${p.success} message=${p.message}`);
  } else {
    log(`  ${msg.type}: id=${msg.id || '-'}`);
  }
}

// ---------------- WebSocket 帧处理 ----------------

function sendFrame(client, opcode, payload) {
  if (client.socket.destroyed || !client.socket.writable) return false;

  const len = payload.length;
  let header;

  if (len < 126) {
    header = Buffer.from([0x80 | opcode, len]);
  } else if (len < 65536) {
    header = Buffer.alloc(4);
    header[0] = 0x80 | opcode;
    header[1] = 126;
    header.writeUInt16BE(len, 2);
  } else {
    header = Buffer.alloc(10);
    header[0] = 0x80 | opcode;
    header[1] = 127;
    header.writeBigUInt64BE(BigInt(len), 2);
  }

  client.socket.write(Buffer.concat([header, payload]));
  return true;
}

function sendText(client, text) {
  return sendFrame(client, 0x1, Buffer.from(text, 'utf8'));
}

// 从缓冲区里取出一帧；数据不够时返回 null
function tryParseFrame(buf) {
  if (buf.length < 2) return null;

  const first = buf[0];
  const second = buf[1];
  const fin = (first & 0x80) !== 0;
  const opcode = first & 0x0f;
  const masked = (second & 0x80) !== 0;

  let len = second & 0x7f;
  let offset = 2;

  if (len === 126) {
    if (buf.length < 4) return null;
    len = buf.readUInt16BE(2);
    offset = 4;
  } else if (len === 127) {
    if (buf.length < 10) return null;
    const big = buf.readBigUInt64BE(2);
    if (big > BigInt(Number.MAX_SAFE_INTEGER)) return null;
    len = Number(big);
    offset = 10;
  }

  const maskLen = masked ? 4 : 0;
  if (buf.length < offset + maskLen + len) return null;

  let payload = buf.subarray(offset + maskLen, offset + maskLen + len);

  if (masked) {
    const mask = buf.subarray(offset, offset + 4);
    const unmasked = Buffer.alloc(len);
    for (let i = 0; i < len; i++) unmasked[i] = payload[i] ^ mask[i & 3];
    payload = unmasked;
  }

  return { fin, opcode, payload, consumed: offset + maskLen + len };
}

function handleFrame(client, frame) {
  // 控制帧
  if (frame.opcode === 0x8) {
    sendFrame(client, 0x8, frame.payload.subarray(0, 2));
    client.socket.end();
    return;
  }

  if (frame.opcode === 0x9) {
    sendFrame(client, 0xa, frame.payload);
    return;
  }

  if (frame.opcode === 0xa) return;

  // 数据帧（支持分片）
  if (frame.opcode !== 0x0 && frame.opcode !== 0x1 && frame.opcode !== 0x2) {
    log(`  忽略未知 opcode ${frame.opcode}`);
    return;
  }

  client.fragments.push(frame.payload);
  if (!frame.fin) return;

  const text = Buffer.concat(client.fragments).toString('utf8');
  client.fragments = [];
  handleMessage(client, text);
}

function handleMessage(client, text) {
  let msg;
  try {
    msg = JSON.parse(text);
  } catch {
    log(`  收到非 JSON 报文，已忽略：${text.slice(0, 200)}`);
    return;
  }

  if (!msg || typeof msg !== 'object' || !msg.type) {
    log('  收到缺少 type 的报文，已忽略');
    return;
  }

  record(msg, 'ws');
  describe(msg);

  if (msg.type === 'hello') {
    client.deviceId = msg.deviceId || '';
    flushPending(client);
    return;
  }

  // 客户端按心跳间隔发 ping：回一个 pong，顺带验证双向保活
  if (msg.type === 'ping') {
    sendText(client, JSON.stringify({
      type: 'pong',
      id: msg.id,
      ts: now(),
      deviceId: msg.deviceId || client.deviceId,
      payload: null
    }));
  }
}

function onData(client, chunk) {
  client.buffer = Buffer.concat([client.buffer, chunk]);

  while (true) {
    const frame = tryParseFrame(client.buffer);
    if (!frame) break;
    client.buffer = client.buffer.subarray(frame.consumed);
    handleFrame(client, frame);
  }
}

// 把待发队列里属于该设备的指令推给它
function flushPending(client) {
  for (let i = 0; i < pending.length; i++) {
    const env = pending[i];
    if (env.deviceId && client.deviceId && env.deviceId !== client.deviceId) continue;
    if (sendText(client, JSON.stringify(env))) {
      pending.splice(i, 1);
      i--;
      log(`  已推送排队指令 ${env.id} ${env.payload.module}/${env.payload.command}`);
    }
  }
}

// 下发指令：优先给在线的 WebSocket 设备，否则进队列等轮询
function deliver(env) {
  let sent = 0;

  for (const client of clients) {
    if (env.deviceId && client.deviceId && env.deviceId !== client.deviceId) continue;
    if (sendText(client, JSON.stringify(env))) sent++;
  }

  if (sent === 0) {
    pending.push(env);
    log(`已入队指令 ${env.id} ${env.payload.module}/${env.payload.command}`);
  } else {
    log(`已下发指令 ${env.id} ${env.payload.module}/${env.payload.command}（${sent} 个连接）`);
  }

  return sent;
}

function broadcastText(text) {
  let sent = 0;
  for (const client of clients) {
    if (sendText(client, text)) sent++;
  }
  return sent;
}

// ---------------- HTTP ----------------

function readJson(body) {
  if (!body) return null;
  try {
    return JSON.parse(body);
  } catch {
    return { _raw: body.slice(0, 500) };
  }
}

function sendJson(res, status, body) {
  res.writeHead(status, { 'Content-Type': 'application/json' });
  res.end(JSON.stringify(body));
}

const server = http.createServer((req, res) => {
  let body = '';
  req.on('data', (chunk) => { body += chunk; });
  req.on('end', () => {
    const u = new URL(req.url, 'http://127.0.0.1');
    const path = u.pathname;
    const apiKey = req.headers['x-api-key'] || '';
    const json = readJson(body);

    // ---------- 管理接口 ----------
    if (path === '/admin/queue' && req.method === 'POST') {
      const payload = json && json.payload ? json.payload : json;
      const deviceId = (json && json.deviceId) || (received.find((m) => m.deviceId) || {}).deviceId || '';
      const env = makeEnvelope(deviceId, {
        module: payload.module,
        command: payload.command,
        args: payload.args ?? null
      });
      const sent = deliver(env);
      sendJson(res, 200, { ...env, sent });
      return;
    }

    if (path === '/admin/ping' && req.method === 'POST') {
      const deviceId = (json && json.deviceId) || (received.find((m) => m.deviceId) || {}).deviceId || '';
      const env = { type: 'ping', id: newId('ping'), ts: now(), deviceId, payload: null };
      const sent = broadcastText(JSON.stringify(env));
      log(`已发送 ping ${env.id}（${sent} 个连接）`);
      sendJson(res, 200, { ...env, sent });
      return;
    }

    if (path === '/admin/drop' && req.method === 'POST') {
      const count = clients.size;
      for (const client of clients) client.socket.destroy();
      clients.clear();
      log(`已强制断开 ${count} 个 WebSocket 连接`);
      sendJson(res, 200, { dropped: count });
      return;
    }

    if (path === '/admin/send' && req.method === 'POST') {
      let text = json && typeof json.text === 'string' ? json.text : '';

      if (json && typeof json.size === 'number') {
        // 构造一条超限报文：size 字节的填充 + 合法信封外壳
        const filler = 'x'.repeat(Math.max(0, json.size));
        text = JSON.stringify({
          type: 'command',
          id: newId('big'),
          ts: now(),
          deviceId: '',
          payload: { module: 'optimization', command: 'get-status', filler }
        });
      }

      const sent = broadcastText(text);
      log(`已原样下发 ${Buffer.byteLength(text)} 字节（${sent} 个连接）`);
      sendJson(res, 200, { bytes: Buffer.byteLength(text), sent });
      return;
    }

    if (path === '/admin/log') {
      sendJson(res, 200, received);
      return;
    }

    if (path === '/admin/state') {
      sendJson(res, 200, {
        wsClients: [...clients].map((c) => ({
          deviceId: c.deviceId,
          apiKey: c.apiKey,
          connectedAt: new Date(c.connectedAt).toISOString()
        })),
        pending: pending.length,
        received: received.length
      });
      return;
    }

    if (path === '/admin/clear') {
      pending.length = 0;
      received.length = 0;
      sendJson(res, 200, { ok: true });
      return;
    }

    // ---------- 设备接口（HTTP 轮询） ----------
    if (path.startsWith('/api/v1/devices/')) {
      log(`${req.method} ${path}${u.search}  apiKey=${apiKey || '-'}`);

      if (json && json.type) {
        record(json, 'http');
        describe(json);
      }

      if (path.endsWith('/commands')) {
        const cmd = pending.shift();
        res.writeHead(200, { 'Content-Type': 'application/json' });
        res.end(cmd ? JSON.stringify(cmd) : '');   // 空响应体 = 暂无指令
        return;
      }

      // hello / status / results / messages 一律回 200
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end('{}');
      return;
    }

    res.writeHead(404, { 'Content-Type': 'application/json' });
    res.end('{"error":"not found"}');
  });
});

// ---------------- WebSocket 握手 ----------------

server.on('upgrade', (req, socket) => {
  const u = new URL(req.url, 'http://127.0.0.1');

  if (u.pathname !== '/ws/device') {
    socket.destroy();
    return;
  }

  const key = req.headers['sec-websocket-key'];
  if (!key) {
    socket.destroy();
    return;
  }

  const accept = crypto.createHash('sha1').update(key + WS_GUID).digest('base64');

  socket.write(
    'HTTP/1.1 101 Switching Protocols\r\n' +
    'Upgrade: websocket\r\n' +
    'Connection: Upgrade\r\n' +
    `Sec-WebSocket-Accept: ${accept}\r\n\r\n`);
  socket.setNoDelay(true);

  const client = {
    socket,
    deviceId: '',
    apiKey: req.headers['x-api-key'] || '',
    connectedAt: Date.now(),
    buffer: Buffer.alloc(0),
    fragments: []
  };

  clients.add(client);
  log(`WebSocket 已连接（apiKey=${client.apiKey || '-'}）`);

  socket.on('data', (chunk) => {
    try {
      onData(client, chunk);
    } catch (err) {
      log(`  帧解析失败：${err.message}`);
      socket.destroy();
    }
  });

  socket.on('close', () => {
    clients.delete(client);
    log('WebSocket 已断开');
  });

  socket.on('error', () => {
    clients.delete(client);
  });
});

server.listen(port, '127.0.0.1', () => {
  log(`Polaris 云端测试服务端已启动：http://127.0.0.1:${port}`);
  log(`WebSocket：ws://127.0.0.1:${port}/ws/device`);
  log('管理接口：POST /admin/queue | /admin/ping | /admin/drop | /admin/send   GET /admin/log | /admin/state   POST /admin/clear');
});
