import { Component, computed, inject } from '@angular/core';
import { ApiStatusStore, hoursUntil, type PauseReason } from '../../state/api-status.store';

/** What each pause says. `daily-quota` is the only one that also stops search; a reason this build doesn't know gets a generic line. */
export function pauseMessage(reason: PauseReason, until: Date | null): string {
  const hours = hoursUntil(until);
  switch (reason) {
    case 'daily-quota':
      return `The demo is resting until 00:00 UTC (in ${hours} h) because it used most of today's free Azure allowance. Nothing is billed; it just stops.`;
    case 'daily-cap':
      return "Today's budget for AI answers is used; answers come back at 00:00 UTC. Keyword search still works.";
    case 'database-paused':
      return "Answers are paused because the demo's database has used its free allowance for the month. Keyword search still works.";
    case 'update-pending':
      return 'The demo is being updated, so answers are paused for a moment. Keyword search still works.';
    case 'state-unwritable':
      return "Answers are paused because the demo can't record their usage right now; they come back shortly. Keyword search still works.";
    default:
      return 'Answers are paused for now. Keyword search still works.';
  }
}

/** One banner for the whole app: waking up, unreachable, or paused. A pause is shown before any question is asked. */
@Component({
  selector: 'app-wake-banner',
  templateUrl: './wake-banner.html',
  styleUrl: './wake-banner.css',
})
export class WakeBanner {
  private readonly status = inject(ApiStatusStore);
  protected readonly state = this.status.state;
  protected readonly problem = this.status.problem;
  protected readonly seconds = this.status.coldStartSeconds;
  protected readonly hours = computed(() => hoursUntil(null));
  protected readonly pause = computed(() => {
    const pause = this.status.pause();
    return pause ? pauseMessage(pause.reason, pause.until) : null;
  });
}
