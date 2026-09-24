using System;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Maui.Controls;
using VideoGameLibraryAndroid.Domain.Entities;

namespace VideoGameLibraryAndroid.Presentation.ViewModels
{
    // Envuelve un Game para la tarjeta de la lista -- lógica de presentación (portada como
    // ImageSource, texto de estrellas) que no pertenece al Domain, mismo criterio que
    // CardVisibleTags/GameViewModel en el escritorio.
    // ObservableObject (no una clase plana) solo por IsSelected: es la única propiedad que
    // cambia después de construir la tarjeta (selección múltiple), el resto se fija una vez
    // en el constructor y no necesita notificar nada.
    public partial class GameCardItem : ObservableObject
    {
        [ObservableProperty]
        private bool isSelected;

        public int Id { get; }
        public string Title { get; }
        public string Platform { get; }
        public string YearText { get; }
        public int Rating { get; }

        // "5,0"/"4,0": la puntuación es siempre un entero 1-5, así que el decimal es
        // constante -- no hace falta CultureInfo para el separador de coma.
        public string RatingText => Rating > 0 ? $"{Rating},0" : string.Empty;
        public bool HasRating => Rating > 0;

        // Observable porque la lista se carga sin las portadas guardadas (lo lento de leer en Neon):
        // la tarjeta empieza con la portada de CoverUrl, si hay, y ApplyCover la sustituye por la
        // guardada cuando llega en segundo plano (ver MainViewModel.LoadMissingCoversAsync).
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasCover))]
        private ImageSource? coverImageSource;

        public bool HasCover => CoverImageSource != null;

        public void ApplyCover(byte[] coverData) =>
            CoverImageSource = ImageSource.FromStream(() => new MemoryStream(coverData));

        // Insignia de estado sobre la carátula: solo tiene sentido en la vista Colección
        // (en Deseados todos los elementos son wishlist, la pestaña ya lo deja claro).
        public bool Played { get; }
        public bool ShowStatusBadge { get; }
        public string StatusText => Played ? "Jugado" : "Pendiente";

        public GameCardItem(Game game)
        {
            Id = game.Id;
            Title = game.Title;
            Platform = game.Platform;
            YearText = game.Year?.ToString() ?? string.Empty;
            Rating = game.Rating;
            Played = game.Played;
            ShowStatusBadge = !game.IsWishlist;
            CoverImageSource = BuildCoverSource(game);
        }

        // internal (no private): reutilizado por TrashItem para no duplicar esta lógica.
        internal static ImageSource? BuildCoverSource(Game game)
        {
            if (game.CoverData is { Length: > 0 })
                return ImageSource.FromStream(() => new MemoryStream(game.CoverData));

            if (!string.IsNullOrEmpty(game.CoverUrl) && Uri.TryCreate(game.CoverUrl, UriKind.Absolute, out var uri))
                return ImageSource.FromUri(uri);

            return null;
        }
    }
}
