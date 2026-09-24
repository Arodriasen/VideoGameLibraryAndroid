using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VideoGameLibraryAndroid.Domain.Entities;
using VideoGameLibraryAndroid.Domain.Repositories;

namespace VideoGameLibraryAndroid.Infrastructure.Persistence
{
    public class GameRepository : IGameRepository
    {
        private readonly GameDbContext _db;

        // Un DbContext no admite dos operaciones a la vez, y este vive durante toda la sesión y lo
        // comparten todas las páginas. Las portadas se cargan en segundo plano (ver
        // MainViewModel.LoadMissingCoversAsync), así que abrir la ficha de un juego mientras llegan
        // coincide seguro con otra consulta: sin este semáforo fallaría con "A second operation was
        // started on this context instance". Cada operación espera su turno.
        private readonly SemaphoreSlim _gate = new(1, 1);

        public event Action? DataChanged;

        public GameRepository(GameDbContext db)
        {
            _db = db;
            EnsureCollectionSettingsTable();
        }

        public void Dispose() => _db.Dispose();

        private async Task<T> RunExclusiveAsync<T>(Func<Task<T>> operation)
        {
            await _gate.WaitAsync();
            try { return await operation(); }
            finally { _gate.Release(); }
        }

        private async Task RunExclusiveAsync(Func<Task> operation)
        {
            await _gate.WaitAsync();
            try { await operation(); }
            finally { _gate.Release(); }
        }

        // No se aplican migraciones de EF Core desde este proyecto: es un cliente independiente
        // que solo consume la base de Neon ya migrada por la app de escritorio (VideoGameLibrary),
        // que es quien posee el esquema. Por eso tampoco se copió la carpeta Migrations/ aquí.

        // Tabla de una sola fila con el nombre visible de la colección. Los identificadores van
        // entre comillas dobles porque Postgres pliega a minúsculas lo que no va entre comillas,
        // y así coinciden con el PascalCase que usa EF Core para el resto de tablas/columnas.
        private void EnsureCollectionSettingsTable()
        {
            _db.Database.ExecuteSqlRaw(
                "CREATE TABLE IF NOT EXISTS \"CollectionSettings\" (\"Id\" integer PRIMARY KEY CHECK (\"Id\" = 1), \"Name\" text NOT NULL DEFAULT '')");
        }

        public Task<string> GetCollectionNameAsync() => RunExclusiveAsync(async () =>
        {
            var rows = await _db.Database.SqlQueryRaw<string>("SELECT \"Name\" FROM \"CollectionSettings\" WHERE \"Id\" = 1").ToListAsync();
            return rows.FirstOrDefault() ?? string.Empty;
        });

        public Task SetCollectionNameAsync(string name) => RunExclusiveAsync(() =>
            _db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"CollectionSettings\" (\"Id\", \"Name\") VALUES (1, {0}) " +
                "ON CONFLICT (\"Id\") DO UPDATE SET \"Name\" = EXCLUDED.\"Name\"", name));

        public Task<List<Game>> GetAllAsync() => RunExclusiveAsync(() =>
            _db.Games.AsNoTracking().Where(g => g.DeletedDate == null).OrderBy(g => g.Title).ToListAsync());

        // Todas las columnas menos "CoverData": la proyección hace que Postgres no tenga que leer
        // las portadas (guardadas aparte, en TOAST). Con Neon recién despertado, leerlas tarda casi
        // un minuto (medido el 2026-09-24: 47,5 s para 139 juegos) frente a medio segundo del resto.
        public Task<List<Game>> GetAllWithoutCoversAsync() => RunExclusiveAsync(() =>
            _db.Games.AsNoTracking()
                .Where(g => g.DeletedDate == null)
                .OrderBy(g => g.Title)
                .Select(g => new Game
                {
                    Id = g.Id,
                    Barcode = g.Barcode,
                    Title = g.Title,
                    Platform = g.Platform,
                    Publisher = g.Publisher,
                    Genre = g.Genre,
                    Tags = g.Tags,
                    Year = g.Year,
                    CoverUrl = g.CoverUrl,
                    Notes = g.Notes,
                    Rating = g.Rating,
                    Played = g.Played,
                    IsWishlist = g.IsWishlist,
                    AddedDate = g.AddedDate,
                    DeletedDate = g.DeletedDate
                })
                .ToListAsync());

        // Tamaño (en bytes) de cada portada guardada. Postgres lo sabe sin leer el contenido
        // (length() de un bytea en TOAST no lo descomprime): instantáneo aunque la base esté
        // dormida. Sirve para saber qué portadas pedir y si una ya cargada ha cambiado desde entonces.
        public Task<Dictionary<int, int>> GetCoverSizesAsync() => RunExclusiveAsync(async () =>
            (await _db.Games.AsNoTracking()
                .Where(g => g.DeletedDate == null && g.CoverData != null)
                .Select(g => new { g.Id, Size = g.CoverData!.Length })
                .ToListAsync())
            .ToDictionary(r => r.Id, r => r.Size));

        public Task<Dictionary<int, byte[]>> GetCoversAsync(IReadOnlyCollection<int> ids) => RunExclusiveAsync(async () =>
        {
            if (ids.Count == 0) return new Dictionary<int, byte[]>();

            var idList = ids.ToList();
            var rows = await _db.Games.AsNoTracking()
                .Where(g => idList.Contains(g.Id) && g.CoverData != null)
                .Select(g => new { g.Id, g.CoverData })
                .ToListAsync();
            return rows.ToDictionary(r => r.Id, r => r.CoverData!);
        });

        // Un solo juego, completo (con portada): lo que necesitan la ficha y la edición, que antes
        // descargaban la colección entera con todas las portadas para quedarse con uno.
        public Task<Game?> GetByIdAsync(int id) => RunExclusiveAsync(() =>
            _db.Games.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id && g.DeletedDate == null));

        public Task<Game?> GetByBarcodeAsync(string barcode)
        {
            if (string.IsNullOrEmpty(barcode)) return Task.FromResult<Game?>(null);
            return RunExclusiveAsync(() => _db.Games.FirstOrDefaultAsync(g => g.Barcode == barcode && g.DeletedDate == null));
        }

        public Task AddAsync(Game game) => RunExclusiveAsync(async () =>
        {
            _db.Games.Add(game);
            try
            {
                await _db.SaveChangesAsync();
                DataChanged?.Invoke();
            }
            catch (DbUpdateException)
            {
                // El _db vive durante toda la sesión de la app: si no se suelta aquí, la entidad
                // fallida se queda en Added para siempre y revienta el SIGUIENTE SaveChangesAsync de
                // cualquier operación, aunque no tenga nada que ver (por eso un "código duplicado"
                // al añadir podía bloquear luego un borrado normal).
                _db.Entry(game).State = EntityState.Detached;
                throw;
            }
        });

        public Task UpdateAsync(Game game) => RunExclusiveAsync(async () =>
        {
            // El DbContext vive durante toda la sesión de la app, así que una edición anterior
            // del mismo juego puede seguir bajo seguimiento con otra instancia distinta.
            // Hay que soltarla antes de adjuntar la nueva o EF Core lanza un conflicto de clave.
            var tracked = _db.ChangeTracker.Entries<Game>()
                .FirstOrDefault(e => e.Entity.Id == game.Id && e.Entity != game);
            if (tracked != null)
                tracked.State = EntityState.Detached;

            // El diálogo de edición no conoce la fecha de alta original (siempre trae el valor
            // por defecto = ahora); hay que preservarla o cada edición la pisaría con la fecha actual.
            game.AddedDate = await _db.Games.AsNoTracking()
                .Where(g => g.Id == game.Id)
                .Select(g => g.AddedDate)
                .FirstOrDefaultAsync();

            _db.Games.Update(game);
            await _db.SaveChangesAsync();
            DataChanged?.Invoke();
        });

        // Borrado suave: el juego pasa a la papelera (ver GetTrashAsync) en vez de borrarse
        // de verdad, para poder recuperarlo. PurgeExpiredTrashAsync limpia lo antiguo.
        public Task DeleteAsync(int id) => RunExclusiveAsync(async () =>
        {
            var game = await _db.Games.FindAsync(id);
            if (game != null)
            {
                game.DeletedDate = DateTime.Now;
                await _db.SaveChangesAsync();
                DataChanged?.Invoke();
            }
        });

        public Task RestoreAsync(int id) => RunExclusiveAsync(async () =>
        {
            var game = await _db.Games.FindAsync(id);
            if (game != null)
            {
                game.DeletedDate = null;
                await _db.SaveChangesAsync();
                DataChanged?.Invoke();
            }
        });

        public Task<List<Game>> GetTrashAsync() => RunExclusiveAsync(() =>
            _db.Games.AsNoTracking()
                .Where(g => g.DeletedDate != null)
                .OrderByDescending(g => g.DeletedDate)
                .ToListAsync());

        // Borrado real, sin paso por la papelera — usado por "Eliminar definitivamente",
        // "Vaciar papelera" y por la limpieza automática de la papelera caducada.
        public Task PermanentlyDeleteAsync(int id) => RunExclusiveAsync(async () =>
        {
            var game = await _db.Games.FindAsync(id);
            if (game != null)
            {
                _db.Games.Remove(game);
                await _db.SaveChangesAsync();
                DataChanged?.Invoke();
            }
        });

        // Se llama al arrancar la app: borra de verdad lo que lleva más de retentionDays en la papelera
        public Task<int> PurgeExpiredTrashAsync(int retentionDays = IGameRepository.TrashRetentionDays) => RunExclusiveAsync(async () =>
        {
            var cutoff = DateTime.Now.AddDays(-retentionDays);
            var expired = await _db.Games.Where(g => g.DeletedDate != null && g.DeletedDate < cutoff).ToListAsync();
            if (expired.Count == 0) return 0;

            _db.Games.RemoveRange(expired);
            await _db.SaveChangesAsync();
            DataChanged?.Invoke();
            return expired.Count;
        });

        // Inserta varios juegos importados de golpe. Cada uno se guarda por separado para que
        // un código de barras duplicado no descarte el resto del lote; la entidad fallida se
        // suelta del seguimiento del contexto (si no, EF reintentaría guardarla en cada fila siguiente).
        public Task<(int Added, int Duplicates)> ImportAsync(IEnumerable<Game> games) => RunExclusiveAsync(async () =>
        {
            int added = 0, duplicates = 0;

            foreach (var game in games)
            {
                _db.Games.Add(game);
                try
                {
                    await _db.SaveChangesAsync();
                    added++;
                }
                catch (DbUpdateException)
                {
                    _db.Entry(game).State = EntityState.Detached;
                    duplicates++;
                }
            }

            if (added > 0) DataChanged?.Invoke();
            return (added, duplicates);
        });
    }
}
