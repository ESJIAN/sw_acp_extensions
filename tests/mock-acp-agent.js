// Spec-compliant ACP v1 mock CLI agent over stdio for automated integration testing
const readline = require('readline');

const rl = readline.createInterface({
  input: process.stdin,
  crlfDelay: Infinity
});

let nextAgentReqId = 1000;
const pendingAgentReqs = new Map();
const sessions = new Map();

function send(obj) {
  process.stdout.write(JSON.stringify(obj) + '\n');
}

function sendAgentRequest(method, params) {
  return new Promise((resolve, reject) => {
    const id = nextAgentReqId++;
    pendingAgentReqs.set(String(id), { resolve, reject });
    send({ jsonrpc: '2.0', id, method, params });
  });
}

rl.on('line', async (line) => {
  const trimmed = line.trim();
  if (!trimmed) return;

  let msg;
  try {
    msg = JSON.parse(trimmed);
  } catch (err) {
    send({
      jsonrpc: '2.0',
      id: null,
      error: { code: -32700, message: 'Parse error: ' + err.message }
    });
    return;
  }

  // Response from Client to Agent's bidirectional request (e.g. session/request_permission, fs/read_text_file)
  if (msg.id !== undefined && !msg.method) {
    const entry = pendingAgentReqs.get(String(msg.id));
    if (entry) {
      pendingAgentReqs.delete(String(msg.id));
      if (msg.error) entry.reject(new Error(msg.error.message));
      else entry.resolve(msg.result);
    }
    return;
  }

  if (msg.method === 'initialize') {
    send({
      jsonrpc: '2.0',
      id: msg.id,
      result: {
        protocolVersion: 1,
        agentInfo: {
          name: 'mock-cad-acp-cli',
          title: 'Mock CAD ACP CLI',
          version: '1.0.0'
        },
        agentCapabilities: {
          promptCapabilities: {
            image: true,
            embeddedContext: true
          },
          mcpCapabilities: {
            http: true,
            sse: true
          }
        }
      }
    });
    return;
  }

  if (msg.method === 'session/new') {
    const sessionId = 'sess_sw_test_001';
    sessions.set(sessionId, {
      cwd: msg.params.cwd,
      mcpServers: msg.params.mcpServers || []
    });
    send({
      jsonrpc: '2.0',
      id: msg.id,
      result: {
        sessionId,
        modes: {
          currentModeId: 'cad_assist',
          availableModes: [
            { id: 'cad_assist', name: 'CAD 辅助模式' },
            { id: 'macro_gen', name: '宏代码生成模式' }
          ]
        }
      }
    });
    return;
  }

  if (msg.method === 'session/prompt') {
    const { sessionId, prompt } = msg.params;
    const sess = sessions.get(sessionId) || { mcpServers: [] };

    // Inspect embedded SolidWorks selection resource block
    let swSummary = 'no-selection';
    for (const block of prompt || []) {
      if (block.type === 'resource' && block.resource && block.resource.text) {
        const parsed = JSON.parse(block.resource.text);
        const names = (parsed.selections || []).map(s => `${s.kind}:${s.name}`).join(', ');
        swSummary = `${parsed.documentTitle} -> [${names}]`;
      }
    }

    // 1. Stream thought
    send({
      jsonrpc: '2.0',
      method: 'session/update',
      params: {
        sessionId,
        update: {
          sessionUpdate: 'agent_thought_chunk',
          content: { type: 'text', text: `已接收 SolidWorks 选中特征上下文: ${swSummary}` }
        }
      }
    });

    // 2. Emit tool call + ask permission via session/request_permission
    send({
      jsonrpc: '2.0',
      method: 'session/update',
      params: {
        sessionId,
        update: {
          sessionUpdate: 'tool_call',
          toolCallId: 'tc_modify_dim_1',
          title: '调用外部 SolidWorks MCP 修改拉伸深度',
          kind: 'edit',
          status: 'pending',
          rawInput: { dimension: 'D1@凸台-拉伸1', newValueMm: 35 }
        }
      }
    });

    const permResp = await sendAgentRequest('session/request_permission', {
      sessionId,
      toolCall: {
        toolCallId: 'tc_modify_dim_1',
        title: '修改特征尺寸 D1@凸台-拉伸1 -> 35mm',
        status: 'pending',
        rawInput: { dimension: 'D1@凸台-拉伸1', newValueMm: 35 }
      },
      options: [
        { optionId: 'allow_once', name: '允许本次', kind: 'allow_once' },
        { optionId: 'reject_once', name: '拒绝', kind: 'reject_once' }
      ]
    });

    const approved = permResp && permResp.outcome && permResp.outcome.outcome === 'selected' && permResp.outcome.optionId === 'allow_once';

    send({
      jsonrpc: '2.0',
      method: 'session/update',
      params: {
        sessionId,
        update: {
          sessionUpdate: 'tool_call_update',
          toolCallId: 'tc_modify_dim_1',
          status: approved ? 'completed' : 'failed',
          rawOutput: { approved, mcpCount: sess.mcpServers.length }
        }
      }
    });

    // 3. Stream final assistant answer
    send({
      jsonrpc: '2.0',
      method: 'session/update',
      params: {
        sessionId,
        update: {
          sessionUpdate: 'agent_message_chunk',
          content: {
            type: 'text',
            text: `上下文解析成功: ${swSummary} | 挂载MCP数: ${sess.mcpServers.length} | 权限审批: ${approved ? '已批准' : '已拒绝'}`
          }
        }
      }
    });

    send({
      jsonrpc: '2.0',
      id: msg.id,
      result: {
        stopReason: 'end_turn'
      }
    });
  }
});
