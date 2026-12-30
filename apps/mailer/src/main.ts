import { provideHttpClient } from '@angular/common/http';
import { bootstrapApplication } from '@angular/platform-browser';
import { provideRouter } from '@angular/router';
import { AppComponent } from './app/app.component';
import { routes } from './app/app.routes';

bootstrapApplication(AppComponent, { providers: [provideRouter(routes), provideHttpClient()] }).catch(() => {
  const root = document.querySelector('mailer-root');
  if (root) root.textContent = 'Mailer could not start. Reload the page to try again.';
});
