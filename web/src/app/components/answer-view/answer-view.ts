import { Component, computed, input, output } from '@angular/core';
import { toSegments } from '../../answers/answer-segments';
import type { SourceRef } from '../../api/api-client';
import type { Turn } from '../../state/chat.store';
import { focusOnClick } from '../focus-on-click';
import { SearchFallback } from '../search-fallback/search-fallback';
import { SourceList } from '../source-list/source-list';
import { sourceAriaLabel, sourceLabel } from './source-label';

/** One turn: the question, then the answer with citation chips (buttons), a refusal, or what went wrong. */
@Component({
  selector: 'app-answer-view',
  imports: [SourceList, SearchFallback],
  templateUrl: './answer-view.html',
  styleUrl: './answer-view.css',
})
export class AnswerView {
  readonly turn = input.required<Turn>();
  readonly clientName = input.required<string>();
  /** The client the turn belongs to; used to search for keyword results when the answer was limited. */
  readonly clientId = input('');
  readonly cite = output<SourceRef>();

  protected readonly segments = computed(() => {
    const turn = this.turn();
    return toSegments(turn.text, turn.citations, turn.sources);
  });
  /** The refusal sentence goes through the same chip rules; the removed `[NO_ANSWER]` can leave leading whitespace. */
  protected readonly refusalSegments = computed(() => {
    const turn = this.turn();
    return toSegments(turn.text.trimStart(), turn.citations, turn.sources);
  });
  protected choose(event: Event, source: SourceRef): void {
    focusOnClick(event);
    this.cite.emit(source);
  }

  protected readonly label = sourceLabel;
  protected readonly ariaLabel = sourceAriaLabel;
}
