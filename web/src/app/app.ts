import { Component } from '@angular/core';
import { RouterOutlet } from '@angular/router';
import { WakeBanner } from './components/wake-banner/wake-banner';

@Component({
  imports: [RouterOutlet, WakeBanner],
  selector: 'app-root',
  styleUrl: './app.css',
  templateUrl: './app.html',
})
export class App {}
