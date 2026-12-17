import { createServer } from 'node:http';

const counts = { insight: 0, embedding: 0, cluster: 0, assistant: 0 };
const respond = (response, body, type = 'application/json') => {
  response.writeHead(200, { 'content-type': type });
  response.end(type === 'application/json' ? JSON.stringify(body) : body);
};

createServer(async (request, response) => {
  try {
    const url = new URL(request.url, 'http://stub');
    if (request.method === 'GET') {
      if (url.pathname === '/counts') return respond(response, counts);
      if (url.pathname === '/health') return respond(response, { ready: true });
      if (url.pathname === '/article') return respond(response,
        `<html><head><title>GPU infrastructure article</title><meta name="author" content="E2E Author"></head><body><article><h1>GPU infrastructure</h1><p>${'GPU infrastructure serving and deployment knowledge for browser validation. '.repeat(8)}</p></article></body></html>`, 'text/html');
      response.writeHead(404).end();
      return;
    }
    if (!url.pathname.startsWith('/v1/')) {
      response.writeHead(204).end();
      return;
    }
    // Node's HTTP stream accepts both Content-Length and .NET's chunked JSON.
    const chunks = [];
    for await (const chunk of request) chunks.push(chunk);
    const body = JSON.parse(Buffer.concat(chunks).toString());
    if (url.pathname.endsWith('/embeddings')) {
      counts.embedding++;
      return respond(response, { data: [{ embedding: [1, ...Array(1535).fill(0)] }], usage: { prompt_tokens: 1, total_tokens: 1 } });
    }
    const system = body.messages?.[0]?.content ?? '';
    const prompt = body.messages?.at(-1)?.content ?? '';
    let result;
    if (system.includes('semantic knowledge clusters')) {
      counts.cluster++;
      await new Promise(resolve => setTimeout(resolve, 1500));
      result = { title: 'GPU Infrastructure', description: 'Serving and deployment knowledge.', keywords: ['gpu', 'infrastructure', 'serving'] };
    } else if (system.includes('toolCalls')) {
      counts.assistant++;
      const deletion = prompt.split('UserMessage:').at(-1).toLowerCase().includes('delete these');
      result = { assistantMessage: '', toolCalls: [{ name: deletion ? 'delete_current_result_set' : 'search_captures',
        arguments: deletion ? {} : { query: 'GPU infrastructure', threshold: 0.6 } }] };
    } else {
      counts.insight++;
      const content = prompt.split('Content:\n').at(-1).split('\n\nRespond')[0].trim();
      result = { title: content.slice(0, 90), summary: content.slice(0, 450), keyInsights: ['Deployment knowledge'], actionItems: [], sourceTitle: null, author: null };
    }
    respond(response, { choices: [{ message: { content: JSON.stringify(result) } }],
      usage: { prompt_tokens: 1, completion_tokens: 1, total_tokens: 2 } });
  } catch (error) {
    response.writeHead(500).end(JSON.stringify({ error: error.message }));
  }
}).listen(9000, '0.0.0.0');
