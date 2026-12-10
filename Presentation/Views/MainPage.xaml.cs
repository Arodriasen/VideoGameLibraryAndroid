using System.Threading.Tasks;
using Microsoft.Maui.ApplicationModel;
using VideoGameLibraryAndroid.Infrastructure.Logging;
using VideoGameLibraryAndroid.Presentation.ViewModels;

namespace VideoGameLibraryAndroid.Presentation.Views;

public partial class MainPage : ContentPage
{
    private MainViewModel? _viewModel;

    // Solo se comprueba una vez por sesión de la app, no en cada reaparición de MainPage.
    private static bool _updateChecked;

    public MainPage()
    {
        InitializeComponent();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();

        if (App.Repository == null)
        {
            await ConnectAsync();
            if (App.Repository == null) return; // ya navegó a Login/Ajustes, o falló
        }

        ConnectingLayer.IsVisible = false;
        ContentLayer.IsVisible = true;

        _viewModel ??= new MainViewModel(App.Repository!, App.DialogService);
        BindingContext = _viewModel;
        await _viewModel.LoadIfNeededAsync();

        if (!_updateChecked)
        {
            _updateChecked = true;
            _ = CheckForUpdateAsync(); // en segundo plano, no bloquea la carga de la colección
        }
    }

    // Mismo criterio que el escritorio (avisar dentro de la app cuando hay una release más
    // nueva en GitHub), adaptado a lo que ya existe aquí: sin ningún Snackbar/toolkit de por
    // medio, basta con el diálogo Sí/No que ya usa el resto de la app y Launcher.OpenAsync (ya
    // incluido en MAUI, no añade ninguna dependencia nueva) para abrir la release en el navegador.
    private async Task CheckForUpdateAsync()
    {
        var update = await App.UpdateCheckService.CheckForUpdateAsync();
        if (update == null) return; // ya está en la última versión, o sin red, o sin releases aún

        var download = await App.DialogService.ShowConfirmAsync(
            $"Hay una versión nueva disponible ({update.Version}). ¿Quieres descargarla?", "Actualización disponible");
        if (download)
            await Launcher.OpenAsync(update.Url);
    }

    // Primer arranque de la sesión de la app: comprobar login y conectar con la base de datos.
    // Una vez App.Repository queda asignado en una ejecución, esto no se repite en apariciones
    // posteriores de la página (ver comprobación en OnAppearing).
    private async System.Threading.Tasks.Task ConnectAsync()
    {
        LoadingIndicator.IsRunning = true;
        LblStatus.Text = string.Empty;

        try
        {
            var loggedIn = await App.AccountService.TryRestoreSessionAsync();
            if (!loggedIn)
            {
                await Shell.Current.GoToAsync(nameof(LoginPage));
                return;
            }

            var config = await App.LoadConfigAsync();

            try
            {
                var remote = await App.AccountService.GetSettingsAsync();
                if (remote != null && !string.IsNullOrEmpty(remote.ConnectionString))
                {
                    await App.ReconnectAsync(remote.ConnectionString);
                    await App.SaveApiKeysAsync(remote.ScanDexToken, remote.IgdbClientId,
                        remote.IgdbClientSecret, remote.RawgApiKey, remote.TheGamesDbApiKey);
                }
            }
            catch (System.Exception ex)
            {
                LoggingService.LogError("Recuperar ajustes de la cuenta al arrancar", ex);
            }

            if (App.Repository == null)
            {
                if (string.IsNullOrEmpty(config.ConnectionString))
                {
                    await Shell.Current.GoToAsync($"{nameof(SettingsPage)}?firstRun=true");
                    return;
                }

                await App.ReconnectAsync(config.ConnectionString);
                App.InitializeApiService(config);
            }
        }
        catch (System.Exception ex)
        {
            LoggingService.LogError("Conectar al arrancar MainPage", ex);
            LblStatus.Text = "No se ha podido conectar con la base de datos.";
            await App.DialogService.ShowErrorAsync(
                $"Revisa la cadena de conexión en Ajustes y tu conexión a internet:\n{ex.Message}",
                "Conexión a la base de datos");
        }
        finally
        {
            LoadingIndicator.IsRunning = false;
        }
    }

    private async void OnSettingsClicked(object? sender, System.EventArgs e)
    {
        await Shell.Current.GoToAsync(nameof(SettingsPage));
    }

    private async void OnTrashClicked(object? sender, System.EventArgs e)
    {
        await Shell.Current.GoToAsync(nameof(TrashPage));
    }

    // Decompilado Microsoft.Maui.Controls.dll para confirmar la causa real del naranja: no es
    // ningún VisualState de MAUI, es SelectableViewHolder.SetSelectionStates pintando
    // Background/Foreground nativos directamente en el ItemView de Android (resuelto de
    // android:attr/colorControlHighlight), un nivel por encima de este Border -- de ahí que
    // ningún Setter puesto en la tarjeta pudiera nunca tocarlo. Con SelectionMode="None" ese
    // código de Android ni se ejecuta, así que el resaltado se hace aquí a mano: un flash breve
    // del velo morado antes de navegar. Confirmado también por decompilación que
    // PointerGestureRecognizer.PointerPressed/Released nunca se disparan en Android (solo están
    // cableados a MotionEventActions.Hover*, es decir, solo a ratón/stylus, nunca al dedo) --
    // este Tapped normal es el único evento de este Border que sí está garantizado.
    //
    // Regresión encontrada por decompilación (no era el Parent, era el sender): TapGestureHandler
    // (Platform) llama a TapGestureRecognizer.SendTapped(view, ...) pasando la View propietaria
    // como primer argumento, y SendTapped hace Tapped?.Invoke(sender, ...) reenviando ESE
    // argumento -- el "sender" de este evento es siempre el Border tocado, nunca el propio
    // TapGestureRecognizer. El "is TapGestureRecognizer" de antes no podía cumplirse jamás.
    private async void OnCardTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Border { BindingContext: GameCardItem item } border) return;

        // En modo selección un toque marca/desmarca la tarjeta en vez de navegar a la ficha.
        if (_viewModel is { IsSelectionMode: true })
        {
            _viewModel.ToggleItemSelectionCommand.Execute(item);
            return;
        }

        if (border.FindByName("PressOverlay") is BoxView overlay)
        {
            overlay.Opacity = 0.3;
            await Task.Delay(120);
            overlay.Opacity = 0;
        }

        if (_viewModel != null)
            await _viewModel.SelectGameCommand.ExecuteAsync(item);
    }

    // Entrada a selección múltiple: pulsación larga sobre una tarjeta, sin icono en la barra.
    // MAUI no trae gesto de pulsación larga de fábrica (ni TapGestureRecognizer ni
    // PointerGestureRecognizer lo dan -- este último, como ya se documentó más arriba, nunca se
    // dispara con el dedo en Android). Como el proyecto solo compila para net10.0-android (ver
    // csproj), se usa la vista nativa directamente -- mismo criterio ya establecido en
    // Infrastructure/Widgets/WidgetSnapshotService.cs -- en vez de añadir un paquete nuevo solo
    // por este gesto.
    //
    // Diagnóstico con logcat en vivo: LongClickable=true + View.LongClick nunca se disparaba
    // pese a llegar los MotionEvent (Down/Move/Up) a la vista nativa. Causa real: el TapGestureRecognizer
    // de este mismo Border ya cuelga su propio OnTouchListener en la vista nativa, y ese listener
    // devuelve "handled" en ACTION_DOWN -- eso hace que Android nunca llame al onTouchEvent() por
    // defecto de la vista, que es donde vive el temporizador interno que dispara performLongClick().
    // Con otro OnTouchListener puesto encima nunca se habría disparado tampoco (Android solo permite
    // uno activo), así que en vez de pelear por ese hueco se usa un GestureDetector propio alimentado
    // desde el evento Touch (que sí nos llega siempre, aunque venga marcado como manejado): el
    // GestureDetector programa su propio long-press internamente en ACTION_DOWN, independiente de
    // lo que devuelva OnDown, así que no le afecta que el evento ya esté "handled".
    //
    // HandlerChanged se dispara una vez por celda cuando CollectionView crea su vista nativa, no
    // en cada reciclado al hacer scroll -- por eso basta suscribirse una sola vez aquí; el
    // BindingContext se lee dentro del propio callback (no se captura de antemano), así que
    // siempre refleja el juego que esa celda reciclada tenga en ese momento.
    private void OnCardHandlerChanged(object? sender, System.EventArgs e)
    {
        if (sender is not Border border) return;
        if (border.Handler?.PlatformView is not Android.Views.View nativeView) return;

        var gestureDetector = new Android.Views.GestureDetector(nativeView.Context,
            new LongPressListener(() =>
            {
                if (_viewModel == null || border.BindingContext is not GameCardItem item) return;

                if (!_viewModel.IsSelectionMode)
                    _viewModel.ToggleSelectionModeCommand.Execute(null);
                _viewModel.ToggleItemSelectionCommand.Execute(item);
            }));

        nativeView.Touch += (_, args) =>
        {
            if (args.Event != null) gestureDetector.OnTouchEvent(args.Event);
        };
    }

    private sealed class LongPressListener(System.Action onLongPress) : Android.Views.GestureDetector.SimpleOnGestureListener
    {
        public override void OnLongPress(Android.Views.MotionEvent e) => onLongPress();
    }

    // DisplayActionSheet necesita un Page -- por eso vive aquí y no en el ViewModel -- mismo
    // criterio que el ActionSheet de "¿Cuál es tu juego?" en GameEditPage.
    private async void OnSortClicked(object? sender, System.EventArgs e)
    {
        if (_viewModel == null) return;

        // Mismas cuatro opciones y mismo orden que el ComboBox "Ordenar" del escritorio.
        var choice = await DisplayActionSheet("Ordenar por", "Cancelar", null,
            "Título (A-Z)", "Plataforma", "Año (más reciente)", "Añadido recientemente");

        if (choice == null || choice == "Cancelar") return; // no tocar el orden actual

        _viewModel.SortOption = choice switch
        {
            "Plataforma" => GameSortOption.Platform,
            "Año (más reciente)" => GameSortOption.YearDesc,
            "Añadido recientemente" => GameSortOption.RecentlyAdded,
            _ => GameSortOption.TitleAsc,
        };
    }
}
