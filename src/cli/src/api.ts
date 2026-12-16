import { ciRunStepsDownload, runStepsDownload } from '@olve/api';
import type { Client } from '@olve/api/client';
import { ApiError, createApiClient, serverProblems } from '@olve/client';
import type { RunKind } from './address';
import { CliError, describe } from './errors';

export type ApiSettings = {
  baseUrl: string;
  /** The bearer for each request; resolved per request so a refresh mid-command is picked up. */
  token: () => Promise<string | undefined>;
  fetch: typeof fetch;
  log(message: string): void;
};

/** The contract's client for one invocation: the bearer attached per request, requests logged with `--verbose`. */
export function createApi(settings: ApiSettings): Client {
  const client = createApiClient({
    baseUrl: settings.baseUrl,
    token: settings.token,
    fetch: settings.fetch,
    headers: { Accept: 'application/json' },
  });
  client.interceptors.request.use((request) => {
    settings.log(`${request.method} ${new URL(request.url).pathname}`);
    return request;
  });
  client.interceptors.response.use((response) => {
    settings.log(`-> ${response.status} ${response.statusText}`);
    return response;
  });
  return client;
}

type SdkResult<T> = { data?: T; error?: unknown; request?: Request; response?: Response };

/**
 * Unwraps a contract call: the data on 2xx; a {@link CliError} with one problem per server error
 * (`field: message`) otherwise, retryable for a 5xx, a 429 or no response at all.
 */
export async function call<T>(promise: Promise<SdkResult<T>>): Promise<T> {
  const result = await promise;
  if (!result.response) {
    const path = result.request ? new URL(result.request.url).pathname : '(unknown)';
    throw new CliError(`Request to ${path} failed: ${describe(result.error)}`, true);
  }
  if (result.response.ok) return result.data as T;
  throw apiError(
    result.response.status,
    result.response.statusText,
    result.error,
    result.response.headers.get('WWW-Authenticate'),
  );
}

/** A failed event stream: the server's answer, else a lost connection (retryable). */
export function streamError(error: unknown, what: string): CliError {
  if (error instanceof ApiError)
    return apiError(error.status, error.statusText, error.body);
  return new CliError(`${what} failed: ${describe(error)}`, true);
}

/** A 401: the instance did not accept the request's token (or it had none). */
export class NotAuthenticatedError extends CliError {}

/** The problems of a non-2xx answer; a 401 says why when the server's challenge does. */
export function apiError(
  status: number,
  statusText: string,
  body: unknown,
  challenge?: string | null,
): CliError {
  if (status === 401) {
    const why = challenge?.match(/error_description="([^"]*)"/)?.[1]?.replace(/\.$/, '');
    return new NotAuthenticatedError(
      `Not authenticated (${status})${why ? `: ${why}` : ''}. Run \`pl login\`.`,
    );
  }
  if (status === 403)
    return new CliError(`Forbidden (${status}): this account may not do that.`);
  const retryable = status >= 500 || status === 429;
  const problems = serverProblems(body);
  if (problems.length) return new CliError(problems, retryable);
  const text = typeof body === 'string' ? body : body ? JSON.stringify(body) : '';
  const detail = text.trim() ? ` — ${snippet(text)}` : '';
  return new CliError(
    `Request failed: ${status} ${statusText}${detail}`.trimEnd(),
    retryable,
  );
}

function snippet(body: string): string {
  const line = body.trim().replace(/\s+/g, ' ');
  return line.length <= 200 ? line : `${line.slice(0, 199)}…`;
}

/** A step file's answer (a deploy or CI run's) with its body unread, so the file streams through. */
export async function downloadStepFile(
  api: Client,
  file: {
    pipelineId: string;
    number: number;
    step: string;
    path: string;
    attempt?: number;
  },
  signal?: AbortSignal,
  kind: RunKind = 'cd',
): Promise<Response> {
  const { attempt, ...path } = file;
  const download = kind === 'ci' ? ciRunStepsDownload : runStepsDownload;
  const result = await download({
    client: api,
    path,
    query: attempt === undefined ? undefined : { attempt },
    headers: { Accept: '*/*' },
    parseAs: 'stream',
    signal,
  });
  await call(Promise.resolve(result));
  return result.response!;
}
