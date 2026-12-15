import { Component, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { SearchModeToggle } from '../../components/search-mode-toggle/search-mode-toggle';
import { SessionStore } from '../../state/session.store';

@Component({
  selector: 'app-client-picker',
  imports: [RouterLink, SearchModeToggle],
  templateUrl: './client-picker.html',
  styleUrl: './client-picker.css',
})
export class ClientPicker {
  protected readonly session = inject(SessionStore);
}
