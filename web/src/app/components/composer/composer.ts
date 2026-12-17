import { Component, computed, input, output, signal } from '@angular/core';

/** The question box: Enter sends, Shift+Enter is a new line, Stop replaces Send while an answer streams. */
@Component({
  selector: 'app-composer',
  templateUrl: './composer.html',
  styleUrl: './composer.css',
})
export class Composer {
  /** Why asking is impossible right now (shown instead of the box's usual hint), or null. */
  readonly unavailableReason = input<string | null>(null);
  readonly streaming = input(false);
  /** The bot check has not produced a token yet, so Send waits. */
  readonly checkPending = input(false);
  readonly send = output<string>();
  readonly stop = output<void>();

  protected readonly text = signal('');
  protected readonly canSend = computed(() => !this.unavailableReason() && !this.streaming() && !this.checkPending() && this.text().trim() !== '');

  protected submit(): void {
    if (!this.canSend()) {
      return;
    }
    this.send.emit(this.text().trim());
    this.text.set('');
  }

  protected onKeydown(event: KeyboardEvent): void {
    if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
      event.preventDefault();
      this.submit();
    }
  }
}
