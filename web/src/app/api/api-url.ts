import type { paths } from './schema';

type ParamNames<P extends string> = P extends `${string}{${infer Name}}${infer Rest}` ? Name | ParamNames<Rest> : never;

/**
 * Builds a URL for one of the API's routes. The path must be a route in the committed contract (`keyof paths`) and
 * its `{placeholders}` must be given, so a renamed route stops `ng build`. This covers the requests that don't go
 * through the typed `api` client: `httpResource` GETs and the streamed POST.
 */
export function apiUrl<P extends keyof paths & string>(
  path: P,
  ...args: [ParamNames<P>] extends [never] ? [] : [params: Record<ParamNames<P>, string>]
): string {
  const params = (args[0] ?? {}) as Record<string, string>;
  return path.replace(/\{([^}]+)\}/g, (_, name: string) => encodeURIComponent(params[name]));
}
