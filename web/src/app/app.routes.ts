import { Routes } from '@angular/router';
import { ChatPage } from './pages/chat/chat';
import { ClientPicker } from './pages/client-picker/client-picker';

export const routes: Routes = [
  { path: '', component: ClientPicker, title: 'PastFix: choose a client' },
  { path: 'clients/:clientId', component: ChatPage, title: 'PastFix' },
  // MSAL lives only in this chunk, so the public bundle stays free of it.
  { path: 'admin', loadChildren: () => import('./admin/admin.routes').then((m) => m.adminRoutes) },
  { path: '**', redirectTo: '' },
];
