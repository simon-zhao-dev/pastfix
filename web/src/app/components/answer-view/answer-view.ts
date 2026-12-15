import { Component, computed, input, output } from '@angular/core';
import { refusalSentence, toSegments } from '../../answers/answer-segments';
import type { SourceRef } from '../../api/api-client';
import type { Turn } from '../../state/chat.store';
import { focusOnClick } from '../focus-on-click';
import { SourceList } from '../source-list/source-list';
import { sourceAriaLabel, sourceLabel } from './source-label';

/** One turn: the question, then the answer with citation chips (buttons), a refusal, or what went wrong. */
@Component({
  selector: 'app-answer-view',
  imports: [SourceList],
  templateUrl: './answer-view.html',
  styleUrl: './answer-view.css',
})
export class AnswerView {
  readonly turn = input.required<Turn>();
  readonly clientName = input.required<string>();
  readonly cite = output<SourceRef>();

  protected readonly segments = computed(() => {
    const turn = this.turn();
    return toSegments(turn.text, turn.citations, turn.sources);
  });
  protected readonly refusal = computed(() => refusalSentence(this.turn().text));
  protected choose(event: Event, source: SourceRef): void {
    focusOnClick(event);
    this.cite.emit(source);
  }

  protected readonly label = sourceLabel;
  protected readonly ariaLabel = sourceAriaLabel;
}
