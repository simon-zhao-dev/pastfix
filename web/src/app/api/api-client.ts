import createClient from 'openapi-fetch';
import type { components, paths } from './schema';

/**
 * The API's JSON routes, typed from the committed contract (`openapi/pastfix-api.json`). The base URL is empty so
 * calls go to the same origin: the dev proxy in development, the host's own routing in production.
 * A renamed route or field in the contract stops `ng build` here and wherever it is used.
 */
export const api = createClient<paths>({ baseUrl: '' });

type Schemas = components['schemas'];

export type ClientInfo = Schemas['ClientInfo'];
export type HealthResponse = Schemas['HealthResponse'];
export type SearchMode = HealthResponse['searchMode'];
export type AnswerEvent = Schemas['AnswerEvent'];
export type SourceRef = Schemas['SourceRef'];
export type UsageEvent = Schemas['AnswerEventUsageEvent'];
export type SectionResult = Schemas['SectionResult'];
export type Ticket = Schemas['Ticket'];
export type ProblemDetails = Schemas['ProblemDetails'];
