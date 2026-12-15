import { Routes } from '@angular/router';
import { ChatPage } from './pages/chat/chat';
import { ClientPicker } from './pages/client-picker/client-picker';

export const routes: Routes = [
  { path: '', component: ClientPicker, title: 'PastFix: choose a client' },
  { path: 'clients/:clientId', component: ChatPage, title: 'PastFix' },
  { path: '**', redirectTo: '' },
];
