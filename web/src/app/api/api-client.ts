import createClient from 'openapi-fetch';
import { runtimeConfig } from '../config/app-config';
import type { components, paths } from './schema';

/**
 * The API's JSON routes, typed from the committed contract (`openapi/pastfix-api.json`). The base URL comes from
 * `config.json` (empty means the same origin: the dev proxy in development). Call it after the config has loaded.
 * A renamed route or field in the contract stops `ng build` here and wherever it is used.
 */
export const createApi = () => createClient<paths>({ baseUrl: runtimeConfig().apiBaseUrl });

type Schemas = components['schemas'];

export type ClientInfo = Schemas['ClientInfo'];
export type HealthResponse = Schemas['HealthResponse'];
export type SearchMode = HealthResponse['searchMode'];
export type AnswerEvent = Schemas['AnswerEvent'];
export type SourceRef = Schemas['SourceRef'];
export type UsageEvent = Schemas['AnswerEventUsageEvent'];
export type SectionResult = Schemas['SectionResult'];
export type Ticket = Schemas['Ticket'];
export type RunbookHit = Schemas['RunbookHit'];
export type TicketHit = Schemas['TicketHit'];
export type ProblemDetails = Schemas['ProblemDetails'];
