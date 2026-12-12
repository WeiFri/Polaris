// Polaris —— 本地 OpenAI 兼容模拟服务（零依赖，仅用 Node 内置模块）
//
// 用途：在不接入真实大模型、不暴露真实 API Key 的前提下，
//       联调 Polaris 的 AI 诊断链路（测试连接 / AI 深度分析 / 各类错误处理）。
//
// 用法：
//   node tools/llm-test-server.js [端口，默认 18081]
//
// Polaris 侧（「AI 诊断 → 大模型配置」）填写：
//   接口地址：http://127.0.0.1:18081
//   模型名：见下方 BEHAVIORS —— 用模型名选择要模拟的行为
//   API Key：任意非空字符串（例如 sk-mock-1234567890）
//
// 约定：
//   - 只监听 127.0.0.1，不对外提供服务；
//   - 请求日志只打印密钥前 4 位，避免把完整密钥留在终端里；
//   - 未知模型名返回 404，方便发现"模型名填错"这类问题。

const http = require('http');
const port = Number(process.argv[2] || process.env.PORT || 18081);

function log(...args) {
  console.log(new Date().toISOString(), ...args);
}

function completion(model, content) {
  const promptTokens = 128;
  const completionTokens = Math.max(1, Math.ceil(content.length / 2));

  return {
    id: 'chatcmpl-' + Date.now().toString(36),
    object: 'chat.completion',
    created: Math.floor(Date.now() / 1000),
    model,
    choices: [
      {
        index: 0,
        message: { role: 'assistant', content },
        finish_reason: 'stop'
      }
    ],
    usage: {
      prompt_tokens: promptTokens,
      completion_tokens: completionTokens,
      total_tokens: promptTokens + completionTokens
    }
  };
}

// 模型名 → 行为。返回值：{ status, body } / { status, raw } / { delayMs, status, body }
const BEHAVIORS = {
  // 连通性测试：客户端要求只回复 OK
  'mock-ok': () => ({ status: 200, body: completion('mock-ok', 'OK') }),

  // 正常分析结果：一条带合法动作 Id，一条没有动作
  'mock-json': () => ({
    status: 200,
    body: completion('mock-json', JSON.stringify({
      summary: '模拟结论：整体可用，内存与临时文件值得顺手清理。',
      findings: [
        {
          title: '模拟发现：内存占用有优化空间',
          severity: 'warning',
          detail: '这是模拟服务返回的结论，用于验证解析、校验与展示链路。',
          actionIds: ['release-memory', 'clean-user-temp']
        },
        {
          title: '模拟发现：暂无需要处理的问题',
          severity: 'info',
          detail: '这条结论不带任何修复动作。',
          actionIds: []
        }
      ]
    }))
  }),

  // 幻觉测试：夹带表外动作 Id，客户端必须把它们全部丢掉
  'mock-hallucinate': () => ({
    status: 200,
    body: completion('mock-hallucinate', JSON.stringify({
      summary: '模拟结论：模型试图推荐表外动作。',
      findings: [
        {
          title: '模拟发现：模型编造了动作',
          severity: 'critical',
          detail: 'actionIds 里既有表外动作也有合法动作，只有合法动作应当保留。',
          actionIds: ['format-disk', 'release-memory']
        },
        {
          title: '模拟发现：整条都是表外动作',
          severity: 'warning',
          detail: '这条结论的动作应当被全部丢弃。',
          actionIds: ['run-powershell', 'delete-system32']
        }
      ]
    }))
  }),

  // 鉴权失败
  'mock-401': () => ({
    status: 401,
    body: { error: { message: 'Invalid API key (mock)', type: 'invalid_request_error' } }
  }),

  // 返回体不是 JSON
  'mock-badjson': () => ({ status: 200, raw: 'this is not json' }),

  // 缺少 choices
  'mock-nochoices': () => ({ status: 200, body: { id: 'chatcmpl-mock', object: 'chat.completion', model: 'mock-nochoices' } }),

  // choices 存在但内容为空
  'mock-empty': () => ({ status: 200, body: completion('mock-empty', '') }),

  // 内容里没有 JSON 对象（解析阶段失败）
  'mock-garbage': () => ({ status: 200, body: completion('mock-garbage', '抱歉，我无法按要求输出 JSON。') }),

  // 慢响应：用于验证客户端超时（Polaris 侧把超时设为 5 秒）
  'mock-slow': () => ({ delayMs: 8000, status: 200, body: completion('mock-slow', 'OK') })
};

function sendJson(res, status, body) {
  const text = JSON.stringify(body);
  res.writeHead(status, {
    'Content-Type': 'application/json; charset=utf-8',
    'Content-Length': Buffer.byteLength(text)
  });
  res.end(text);
}

const server = http.createServer((req, res) => {
  const u = new URL(req.url, 'http://127.0.0.1');

  if (req.method === 'GET' && u.pathname === '/health') {
    sendJson(res, 200, { ok: true, models: Object.keys(BEHAVIORS) });
    return;
  }

  if (req.method !== 'POST' || u.pathname !== '/chat/completions') {
    sendJson(res, 404, { error: { message: 'not found' } });
    return;
  }

  let body = '';
  req.on('data', (chunk) => { body += chunk; });
  req.on('end', () => {
    const auth = req.headers.authorization || '';
    const keyPrefix = auth.startsWith('Bearer ') ? auth.slice(7, 11) : '-';

    let json = null;
    try { json = JSON.parse(body); } catch { json = null; }

    if (!auth.startsWith('Bearer ')) {
      log(`POST /chat/completions  key=${keyPrefix}  -> 401（缺少 Bearer 密钥）`);
      sendJson(res, 401, { error: { message: 'missing bearer token (mock)' } });
      return;
    }

    const model = json && typeof json.model === 'string' ? json.model : '';
    const behavior = BEHAVIORS[model];

    if (!behavior) {
      log(`POST /chat/completions  model=${model || '(空)'}  key=${keyPrefix}  -> 404（未知模型）`);
      sendJson(res, 404, { error: { message: `model not found: ${model || '(empty)'}` } });
      return;
    }

    const result = behavior();
    const finish = () => {
      log(`POST /chat/completions  model=${model}  key=${keyPrefix}  -> ${result.status}`);

      if (result.raw !== undefined) {
        res.writeHead(result.status, { 'Content-Type': 'text/plain; charset=utf-8' });
        res.end(result.raw);
        return;
      }

      sendJson(res, result.status, result.body);
    };

    if (result.delayMs) {
      const timer = setTimeout(finish, result.delayMs);
      // 客户端超时后会主动断开：清理定时器，避免对已关闭的连接写数据
      res.on('close', () => clearTimeout(timer));
      return;
    }

    finish();
  });
});

server.listen(port, '127.0.0.1', () => {
  log(`Polaris 大模型模拟服务已启动：http://127.0.0.1:${port}`);
  log(`可用模型：${Object.keys(BEHAVIORS).join(', ')}`);
});
