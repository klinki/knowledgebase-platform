import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';

import {
  AuthService,
  TelegramLinkStatus,
  UpdateUserLanguagePreferencesRequest,
  UserLanguagePreferences,
} from '../../core/services/auth.service';
import { SettingsComponent } from './settings.component';

describe('SettingsComponent', () => {
  afterEach(() => {
    vi.restoreAllMocks();
    vi.useRealTimers();
  });

  it('loads preferences and saves updated language settings', async () => {
    const authServiceStub = createAuthServiceStub();
    const fixture = await createComponent(authServiceStub);
    const component = fixture.componentInstance;

    expect(component.defaultLanguageCode()).toBe('en');
    expect(component.preservedLanguageCodes()).toEqual(['fr']);

    component.setDefaultLanguage('de');
    component.togglePreserved('en', true);
    await component.save();
    await fixture.whenStable();

    expect(authServiceStub.updatePreferences).toHaveBeenCalledWith({
      defaultLanguageCode: 'de',
      preservedLanguageCodes: ['en', 'fr'],
    });
    expect(authServiceStub.currentUser().defaultLanguageCode).toBe('de');
    expect(authServiceStub.currentUser().preservedLanguageCodes).toEqual(['en', 'fr']);
    expect(pageText(fixture)).toContain('Language preferences saved.');
  });

  it('shows unlinked state and renders a newly issued code', async () => {
    const expiresAt = new Date(Date.now() + 60_000).toISOString();
    const authServiceStub = createAuthServiceStub();
    authServiceStub.getTelegramStatus
      .mockResolvedValueOnce({ isLinked: false })
      .mockResolvedValueOnce({
        isLinked: false,
        pendingCode: { code: 'SNT-ISSUED', expiresAt },
      });
    authServiceStub.issueTelegramLinkCode.mockResolvedValue({ code: 'SNT-ISSUED', expiresAt });
    const fixture = await createComponent(authServiceStub);

    expect(pageText(fixture)).toContain('Telegram is not linked.');

    findButton(fixture, 'Issue link code').click();
    await fixture.whenStable();

    expect(authServiceStub.issueTelegramLinkCode).toHaveBeenCalledOnce();
    expect(pageText(fixture)).toContain('SNT-ISSUED');
    expect(pageText(fixture)).toContain('Expires in');
    expect(fixture.componentInstance.telegramCodeExpired()).toBe(false);
  });

  it('shows linked state and updates to unlinked after unlink interaction', async () => {
    const authServiceStub = createAuthServiceStub();
    authServiceStub.getTelegramStatus
      .mockResolvedValueOnce({
        isLinked: true,
        telegramChatId: 12345,
        chatDisplayName: 'Ada Lovelace',
        linkedAt: '2026-08-11T04:00:00Z',
      })
      .mockResolvedValueOnce({ isLinked: false });
    const fixture = await createComponent(authServiceStub);

    expect(pageText(fixture)).toContain('Linked to chat Ada Lovelace');

    findButton(fixture, 'Unlink Telegram').click();
    await fixture.whenStable();

    expect(authServiceStub.unlinkTelegram).toHaveBeenCalledOnce();
    expect(pageText(fixture)).toContain('Telegram is not linked.');
    expect(findButton(fixture, 'Unlink Telegram').disabled).toBe(true);
  });

  it('stops the countdown and renders an explicit expired state', async () => {
    vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] });
    vi.setSystemTime(new Date('2026-08-11T05:00:00Z'));
    const clearIntervalSpy = vi.spyOn(globalThis, 'clearInterval');
    const authServiceStub = createAuthServiceStub({
      isLinked: false,
      pendingCode: {
        code: 'SNT-EXPIRE',
        expiresAt: new Date(Date.now() + 1000).toISOString(),
      },
    });
    const fixture = await createComponent(authServiceStub);

    expect(pageText(fixture)).toContain('Expires in 1s.');

    await vi.advanceTimersByTimeAsync(1000);
    await fixture.whenStable();

    expect(fixture.componentInstance.telegramCodeExpired()).toBe(true);
    expect(pageText(fixture)).toContain('Link code expired. Issue a new code.');
    expect(pageText(fixture)).not.toContain('Expires in 0s.');
    expect(clearIntervalSpy).toHaveBeenCalled();
  });

  it('does not restart a countdown when a status request finishes after navigation', async () => {
    const authServiceStub = createAuthServiceStub();
    const fixture = await createComponent(authServiceStub);
    let resolveStatus!: (status: TelegramLinkStatus) => void;
    authServiceStub.getTelegramStatus.mockReturnValueOnce(
      new Promise<TelegramLinkStatus>((resolve) => {
        resolveStatus = resolve;
      }),
    );
    const setIntervalSpy = vi.spyOn(globalThis, 'setInterval');

    const refresh = fixture.componentInstance.refreshTelegramStatus();
    fixture.destroy();
    resolveStatus({
      isLinked: false,
      pendingCode: { code: 'SNT-LATE', expiresAt: new Date(Date.now() + 60_000).toISOString() },
    });
    await refresh;

    expect(setIntervalSpy.mock.calls.filter((call) => call[1] === 1000)).toHaveLength(0);
    setIntervalSpy.mockRestore();
  });

  it.each(['issue', 'unlink'])(
    'does not refresh status after a late %s response following navigation',
    async (operation) => {
      const authServiceStub = createAuthServiceStub();
      const fixture = await createComponent(authServiceStub);
      let resolveMutation!: (value: unknown) => void;
      const mutation = new Promise((resolve) => {
        resolveMutation = resolve;
      });
      if (operation === 'issue') {
        authServiceStub.issueTelegramLinkCode.mockReturnValueOnce(mutation);
      } else {
        authServiceStub.unlinkTelegram.mockReturnValueOnce(mutation);
      }

      const completion =
        operation === 'issue'
          ? fixture.componentInstance.issueTelegramCode()
          : fixture.componentInstance.unlinkTelegram();
      fixture.destroy();
      resolveMutation(undefined);
      await completion;

      expect(authServiceStub.getTelegramStatus).toHaveBeenCalledOnce();
    },
  );

  it('does not request Telegram status when initialization completes after navigation', async () => {
    const authServiceStub = createAuthServiceStub();
    let resolvePreferences!: (preferences: UserLanguagePreferences) => void;
    authServiceStub.getPreferences.mockReturnValueOnce(
      new Promise<UserLanguagePreferences>((resolve) => {
        resolvePreferences = resolve;
      }),
    );
    const fixture = await createComponent(authServiceStub, false);
    await vi.waitFor(() => expect(authServiceStub.getPreferences).toHaveBeenCalledOnce());

    fixture.destroy();
    resolvePreferences({
      defaultLanguageCode: 'en',
      preservedLanguageCodes: [],
      supportedLanguages: supportedLanguages(),
    });
    await vi.waitFor(() => expect(fixture.componentInstance.loading()).toBe(false));

    expect(authServiceStub.getTelegramStatus).not.toHaveBeenCalled();
  });
});

function createAuthServiceStub(initialTelegramStatus: TelegramLinkStatus = { isLinked: false }) {
  const currentUser = signal({
    id: 'user-1',
    email: 'member@example.com',
    displayName: 'Member',
    role: 'member',
    defaultLanguageCode: 'en',
    preservedLanguageCodes: ['fr'],
  });

  const updatePreferences = vi
    .fn()
    .mockImplementation(async (request: UpdateUserLanguagePreferencesRequest) => {
      currentUser.set({
        ...currentUser(),
        defaultLanguageCode: request.defaultLanguageCode,
        preservedLanguageCodes: request.preservedLanguageCodes,
      });

      return {
        defaultLanguageCode: request.defaultLanguageCode,
        preservedLanguageCodes: request.preservedLanguageCodes,
        supportedLanguages: supportedLanguages(),
      };
    });

  return {
    currentUser,
    getPreferences: vi.fn().mockResolvedValue({
      defaultLanguageCode: 'en',
      preservedLanguageCodes: ['fr'],
      supportedLanguages: supportedLanguages(),
    }),
    updatePreferences,
    getTelegramStatus: vi.fn().mockResolvedValue(initialTelegramStatus),
    issueTelegramLinkCode: vi.fn().mockResolvedValue({
      code: 'SNT-TEST',
      expiresAt: new Date(Date.now() + 60_000).toISOString(),
    }),
    unlinkTelegram: vi.fn().mockResolvedValue(undefined),
  };
}

async function createComponent(
  authServiceStub: ReturnType<typeof createAuthServiceStub>,
  waitForStable = true,
): Promise<ComponentFixture<SettingsComponent>> {
  await TestBed.configureTestingModule({
    imports: [SettingsComponent],
    providers: [
      {
        provide: AuthService,
        useValue: authServiceStub,
      },
    ],
  }).compileComponents();

  const fixture = TestBed.createComponent(SettingsComponent);
  if (waitForStable) {
    await fixture.whenStable();
  }
  return fixture;
}

function supportedLanguages() {
  return [
    { code: 'de', displayName: 'German' },
    { code: 'en', displayName: 'English' },
    { code: 'fr', displayName: 'French' },
  ];
}

function pageText(fixture: ComponentFixture<SettingsComponent>): string {
  return (fixture.nativeElement as HTMLElement).textContent ?? '';
}

function findButton(fixture: ComponentFixture<SettingsComponent>, text: string): HTMLButtonElement {
  const button = Array.from((fixture.nativeElement as HTMLElement).querySelectorAll('button')).find(
    (candidate) => candidate.textContent?.trim() === text,
  );
  if (!(button instanceof HTMLButtonElement)) {
    throw new Error(`Button not found: ${text}`);
  }

  return button;
}
