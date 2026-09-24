using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Maui.Controls;
using VideoGameLibraryAndroid.Application.Abstractions;
using VideoGameLibraryAndroid.Application.Models;
using VideoGameLibraryAndroid.Infrastructure.Logging;
using VideoGameLibraryAndroid.Presentation.Views;

namespace VideoGameLibraryAndroid.Presentation.ViewModels
{
    public partial class LoginViewModel : ObservableObject
    {
        private readonly IAccountService _accountService;
        private readonly IAppDialogService _dialogService;

        [ObservableProperty]
        private string email = string.Empty;

        [ObservableProperty]
        private string password = string.Empty;

        [ObservableProperty]
        private bool rememberMe = true;

        [ObservableProperty]
        private bool isBusy;

        public LoginViewModel(IAccountService accountService, IAppDialogService dialogService)
        {
            _accountService = accountService;
            _dialogService = dialogService;
        }

        public async Task LoadAsync()
        {
            var remembered = await App.LoadRememberedLoginAsync();
            if (remembered != null)
            {
                Email = remembered.Email;
                Password = remembered.Password;
            }
        }

        [RelayCommand]
        private async Task SignInAsync()
        {
            if (!await ValidateInputAsync()) return;

            IsBusy = true;
            try
            {
                await _accountService.SignInAsync(Email.Trim(), Password);
                await ResolveAfterLoginAsync();
            }
            catch (InvalidCredentialsException)
            {
                // Error del usuario, no de la app: no se registra
                await _dialogService.ShowErrorAsync(
                    "Correo o contraseña incorrectos. Si no la recuerdas, usa \"¿Olvidaste tu contraseña?\".",
                    "Imposible iniciar sesión");
            }
            catch (EmailNotConfirmedException)
            {
                await _dialogService.ShowWarningAsync(
                    "Tu cuenta todavía no está confirmada. Revisa tu correo (también la carpeta de spam) y pulsa el enlace de confirmación.",
                    "Imposible iniciar sesión");
            }
            catch (Exception ex)
            {
                // Servicio caído, sin conexión, sin respuesta a tiempo o cualquier otro fallo: el
                // detalle técnico va al registro de errores, el usuario solo necesita saber que reintente
                LoggingService.LogError("Iniciar sesión", ex);
                await _dialogService.ShowErrorAsync("Imposible iniciar sesión, reinténtelo más tarde.", "Imposible iniciar sesión");
            }
            finally
            {
                IsBusy = false;
            }
        }

        [RelayCommand]
        private async Task SignUpAsync()
        {
            if (!await ValidateInputAsync()) return;

            IsBusy = true;
            try
            {
                var result = await _accountService.SignUpAsync(Email.Trim(), Password);
                if (result == SignUpResult.ConfirmationRequired)
                {
                    await _dialogService.ShowInfoAsync(
                        "Cuenta creada. Revisa tu correo para confirmarla y luego inicia sesión aquí.",
                        "Confirma tu correo");
                    return;
                }

                await ResolveAfterLoginAsync();
            }
            catch (AccountServiceUnavailableException ex)
            {
                LoggingService.LogError("Crear cuenta", ex);
                await _dialogService.ShowErrorAsync("Imposible crear la cuenta, reinténtelo más tarde.", "Imposible crear la cuenta");
            }
            catch (Exception ex)
            {
                // Aquí el mensaje de Supabase sí es útil (p. ej. "ya existe una cuenta con ese correo")
                LoggingService.LogError("Crear cuenta", ex);
                await _dialogService.ShowErrorAsync($"No se ha podido crear la cuenta:\n{ex.Message}");
            }
            finally
            {
                IsBusy = false;
            }
        }

        [RelayCommand]
        private async Task GoToForgotPasswordAsync()
        {
            await Shell.Current.GoToAsync($"{nameof(ForgotPasswordPage)}?email={Uri.EscapeDataString(Email.Trim())}");
        }

        private async Task<bool> ValidateInputAsync()
        {
            if (Email.Trim().Length > 0 && Password.Length > 0) return true;

            await _dialogService.ShowWarningAsync("Introduce tu correo y contraseña.");
            return false;
        }

        // Tras iniciar sesión o crear cuenta con éxito: guarda o borra las credenciales
        // recordadas según la casilla, y si la cuenta está vacía (nueva) pero este dispositivo ya
        // tenía una configuración local, ofrece subirla una vez. Termina volviendo a MainPage,
        // que retoma el arranque normal (conectar con la cadena que haya, propia o recién subida).
        private async Task ResolveAfterLoginAsync()
        {
            if (RememberMe)
                await App.SaveRememberedLoginAsync(Email.Trim(), Password);
            else
                App.ClearRememberedLogin();

            UserSettings? remote;
            try
            {
                remote = await _accountService.GetSettingsAsync();
            }
            catch (Exception ex)
            {
                // No se sabe qué tiene la cuenta: NO se ofrece subir la configuración local (podría
                // pisar la de la cuenta). Se sigue con la de este dispositivo; MainPage vuelve a
                // intentar leer la de la cuenta al retomar el arranque.
                LoggingService.LogError("Recuperar ajustes de la cuenta tras iniciar sesión", ex);
                await Shell.Current.GoToAsync($"//{nameof(MainPage)}");
                return;
            }

            if (remote == null || string.IsNullOrEmpty(remote.ConnectionString))
            {
                var local = await App.LoadConfigAsync();
                if (!string.IsNullOrEmpty(local.ConnectionString))
                {
                    var upload = await _dialogService.ShowConfirmAsync(
                        "Este dispositivo ya tiene una configuración guardada (cadena de conexión y claves de API). " +
                        "¿Quieres subirla a tu cuenta para tenerla disponible en tus demás dispositivos?",
                        "Sincronizar configuración");

                    if (upload)
                    {
                        try
                        {
                            await _accountService.SaveSettingsAsync(new UserSettings
                            {
                                ConnectionString = local.ConnectionString,
                                ScanDexToken = local.ScanDexToken,
                                IgdbClientId = local.IgdbClientId,
                                IgdbClientSecret = local.IgdbClientSecret,
                                RawgApiKey = local.RawgApiKey,
                                TheGamesDbApiKey = local.TheGamesDbApiKey
                            });
                        }
                        catch (Exception ex)
                        {
                            LoggingService.LogError("Subir configuración local a la cuenta", ex);
                            await _dialogService.ShowErrorAsync($"No se ha podido subir la configuración a tu cuenta:\n{ex.Message}");
                        }
                    }
                }
            }

            await Shell.Current.GoToAsync($"//{nameof(MainPage)}");
        }
    }
}
