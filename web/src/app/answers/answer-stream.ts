import { apiUrl } from '../api/api-url';
import type { AnswerEvent, SearchMode } from '../api/api-client';
import { parseSse } from './sse-parser';

/** Why an answer could not be read: a problem response before the stream, a broken stream, or an unreadable event. */
export class AnswerStreamError extends Error {
  constructor(
    message: string,
    readonly status?: number,
    /** The problem response's `type` (e.g. `urn:pastfix:problem:answer-limit`), when it had one. */
    readonly problemType?: string | null,
    /** The `Retry-After` header in seconds, when present. */
    readonly retryAfter?: number | null,
  ) {
    super(message);
    this.name = 'AnswerStreamError';
  }
}

const KNOWN_TYPES: ReadonlySet<string> = new Set(['sources', 'delta', 'citation', 'usage', 'done', 'error']);

/**
 * Asks one question and yields the answer's events. `fetch` rather than `EventSource` so a 400 or 503 problem
 * response can be read (its `detail` becomes the error message) and nothing retries on its own; `signal.abort()`
 * closes the connection. Event types this client doesn't know are skipped. A stream that ends without `done` or
 * `error` is a lost connection. Aborting makes the generator throw the fetch `AbortError`.
 */
export async function* readAnswer(
  clientId: string,
  question: string,
  mode: SearchMode,
  signal: AbortSignal,
  fetchImpl: typeof fetch = (input, init) => fetch(input, init),
  /** The Turnstile token, sent as `X-Turnstile-Token` when the server asks for one. */
  challengeToken: string | null = null,
): AsyncGenerator<AnswerEvent> {
  const response = await fetchImpl(apiUrl('/api/clients/{clientId}/answers', { clientId }), {
    method: 'POST',
    headers: {
      'Content-Type': 'application/json',
      Accept: 'text/event-stream',
      ...(challengeToken ? { 'X-Turnstile-Token': challengeToken } : {}),
    },
    body: JSON.stringify({ question, mode }),
    signal,
  });

  if (!response.ok) {
    const problem = await readProblem(response);
    const seconds = Number(response.headers.get('Retry-After'));
    throw new AnswerStreamError(
      problem.message,
      response.status,
      problem.type,
      Number.isFinite(seconds) && seconds > 0 ? seconds : null,
    );
  }
  if (!response.body) {
    throw new AnswerStreamError('The server sent no answer. Try again.');
  }

  let finished = false;
  for await (const message of parseSse(chunks(response.body))) {
    const event = parseEvent(message.data);
    if (!KNOWN_TYPES.has(event.type)) {
      continue;
    }
    yield event;
    if (event.type === 'done' || event.type === 'error') {
      finished = true;
      break;
    }
  }
  if (!finished) {
    throw new AnswerStreamError('The connection was lost before the answer finished. Try again.');
  }
}

function parseEvent(data: string): AnswerEvent {
  let parsed: unknown;
  try {
    parsed = JSON.parse(data);
  } catch {
    parsed = null;
  }
  if (typeof parsed !== 'object' || parsed === null || typeof (parsed as { type?: unknown }).type !== 'string') {
    throw new AnswerStreamError('The answer could not be read. Try again.');
  }
  return parsed as AnswerEvent;
}

async function* chunks(body: ReadableStream<Uint8Array>): AsyncGenerator<Uint8Array> {
  const reader = body.getReader();
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) {
        return;
      }
      yield value;
    }
  } finally {
    await reader.cancel().catch(() => undefined);
  }
}

async function readProblem(response: Response): Promise<{ message: string; type: string | null }> {
  try {
    const problem = (await response.json()) as { detail?: string | null; title?: string | null; type?: string | null };
    const text = problem.detail ?? problem.title;
    if (text) {
      return { message: text, type: problem.type ?? null };
    }
  } catch {
    // Not a problem document; fall through.
  }
  return { message: `The server could not answer (HTTP ${response.status}). Try again.`, type: null };
}
