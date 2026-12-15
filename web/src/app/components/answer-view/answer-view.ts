import { Component, computed, input, output } from '@angular/core';
import { refusalSentence, toSegments } from '../../answers/answer-segments';
import type { SourceRef } from '../../api/api-client';
import type { Turn } from '../../state/chat.store';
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
    // Safari doesn't focus a button on click; the page returns focus to the opener, so make it the focused element.
    (event.currentTarget as HTMLElement).focus();
    this.cite.emit(source);
  }

  protected readonly label = sourceLabel;
  protected readonly ariaLabel = sourceAriaLabel;
}
