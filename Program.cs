using Microsoft.EntityFrameworkCore;
using FirstApi.Data;
using FirstApi.Models;
using System.Text;
using System.Text.Json;
using FirstApi.Services;
using Microsoft.AspNetCore.Mvc;
//using FirstApi.DTO;

var builder = WebApplication.CreateBuilder(args);


builder.Configuration
    .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
    .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true)
    .AddEnvironmentVariables();

// Добавляем CORS
// Это нужно, если к API будут обращаться из браузера с других доменов
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
    {
        policy.AllowAnyOrigin()   // Разрешаем запросы с любых адресов
              .AllowAnyMethod()   // Разрешаем любые HTTP-методы (GET, POST, DELETE...)
              .AllowAnyHeader();  // Разрешаем любые заголовки
    });
});

// Подключаем базу данных SQLite через Entity Framework Core
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection")));

    // Регистрируем RabbitMQ producer
builder.Services.AddSingleton<RabbitMqProducer>();

// HttpClient для статуса
builder.Services.AddHttpClient("statusClient");

// Логи
builder.Services.AddLogging();

var app = builder.Build();

    // Настройка порта (доступно по сети, а не только локально)
    app.Urls.Add("http://0.0.0.0:5000");


// Подключаем CORS-политику
app.UseCors("AllowAll");

// Автоматически применяем миграции при запуске (если таблиц ещё нет — создаст)
using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    dbContext.Database.Migrate();
 
    // Добавляем тестовый токен в БД, если таблица пустая
    if (!dbContext.UserTokens.Any())
    {
        //Администратор
        dbContext.UserTokens.AddRange(new UserToken
        {
            Token = "AdminToken",
            Email = "admin@example.com",
            CreatedAt = DateTime.UtcNow,
            ValidUntil = DateTime.UtcNow.AddYears(2),
            IsActive = true,
            Role = UserRole.Admin
        });

        //Модератор
        dbContext.UserTokens.AddRange(new UserToken
        {
            Token = "ModeratorToken",
            Email = "moderator@example.com",
            CreatedAt = DateTime.UtcNow,
            ValidUntil = DateTime.UtcNow.AddYears(1),
            IsActive = true,
            Role = UserRole.Moderator
        });

        //Обычный пользователь
        dbContext.UserTokens.AddRange(new UserToken
        {
            Token = "UserToken",
            Email = "user@example.com",
            CreatedAt = DateTime.UtcNow,
            ValidUntil = DateTime.UtcNow.AddYears(1),
            IsActive = true,
            Role = UserRole.User
        });

        await dbContext.SaveChangesAsync();
    }
}

// Middleware для авторизации по токену
    // Этот код выполняется для каждого запроса (кроме "/")
    app.Use(async (context, next) =>
{
    // Разрешаем доступ без токена к корню ("/") и созданию токена (POST /tokens)
    if (context.Request.Path == "/")
    {
        await next();
        return;
    }

    // Пропускаем OPTIONS запросы для CORS
    if (context.Request.Method == "OPTIONS")
    {
        await next();
        return;
    }

    //Проверяем наличие заголовка Authorization
    if (!context.Request.Headers.TryGetValue("Authorization", out var tokenHeader))
    {
        context.Response.StatusCode = 401;
        await context.Response.WriteAsync("Authorization header is missing");
        return;
    }

    // Проверяем что формат "Bearer"
    var token = tokenHeader.ToString();
    if (!token.StartsWith("Bearer "))
    {
        context.Response.StatusCode = 401;
        await context.Response.WriteAsync("Invalid Authorization format. Use: Bearer <token>");
        return;
    }

    token = token.Substring("Bearer ".Length);

    using (var scope = app.Services.CreateScope())
    {
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // Ищем токен в базе
        var userToken = await dbContext.UserTokens
            .FirstOrDefaultAsync(t => t.Token == token &&
                                      t.IsActive &&
                                      (t.ValidUntil == null || t.ValidUntil > DateTime.UtcNow));

        if (userToken == null)
        {
            context.Response.StatusCode = 401;
            await context.Response.WriteAsync("Invalid or expired token");
            return;
        }

        // Сохраняем email пользователя для использования в эндпоинтах
        context.Items["UserEmail"] = userToken.Email;
        context.Items["UserRole"] = userToken.Role;
    }

    await next();
});

//Проверка роли пользователя для эндпоинтов
bool HasRequiredRole(HttpContext context, params UserRole[] requiredRoles)
{
    if (!context.Items.TryGetValue("UserRole", out var roleObj) || roleObj == null)
        return false;

    if (roleObj is UserRole userRole)
    {
        return requiredRoles.Contains(userRole);
    }

    return false;
}

// Обычные эндпоинты
//Проверка, что сервер работает
app.MapGet("/", () => "Сервер работает!");

//Проверка защищённого эндпоинта
app.MapGet("/secret", () => "Это секретные данные, доступные только с токеном.");

// Эндпоинт для добавления токенов в БД (только для админов и модераторов)
app.MapPost("/tokens", async (UserToken token, AppDbContext dbContext, HttpContext context) =>
{
    // Проверяем права доступа (админы и модераторы)
    if (!HasRequiredRole(context, UserRole.Admin, UserRole.Moderator))
    {
        context.Response.StatusCode = 403;
        await context.Response.WriteAsync("Forbidden: Only administrators and moderators can create tokens");
        return;
    }

    token.CreatedAt = DateTime.UtcNow;
    dbContext.UserTokens.Add(token);
    await dbContext.SaveChangesAsync();
    
    context.Response.StatusCode = 201;
});

// Удаление токена по id (только для админов и модераторов)
app.MapDelete("/tokens/{id}", async (int id, AppDbContext dbContext, HttpContext context) =>
{
    // Проверяем права доступа (админы и модераторы)
    if (!HasRequiredRole(context, UserRole.Admin, UserRole.Moderator))
    {
        context.Response.StatusCode = 403;
        await context.Response.WriteAsync("Forbidden: Only administrators and moderators can delete tokens");
        return;
    }

    var token = await dbContext.UserTokens.FindAsync(id);
    if (token == null)
    {
        context.Response.StatusCode = 404;
        await context.Response.WriteAsync("Token not found");
        return;
    }

    dbContext.UserTokens.Remove(token);
    await dbContext.SaveChangesAsync();

    context.Response.StatusCode = 200;
});

// Эндпоинт для удаления пользователя по ID (только для админов)
app.MapDelete("/admin/users/{id}", async (int id, AppDbContext dbContext, HttpContext context) =>
{
    try
    {
        // Проверяем права доступа (только админ)
        if (!HasRequiredRole(context, UserRole.Admin))
        {
            context.Response.StatusCode = 403;
            return Results.Json(new { error = "Forbidden: Only administrators can delete users" }, statusCode: 403);
        }

        // Ищем пользователя по ID
        var user = await dbContext.UserTokens.FindAsync(id);

        if (user == null)
        {
            return Results.NotFound(new { message = $"User with ID {id} not found" });
        }

        // Не позволяем удалять самого себя
        var currentUserEmail = context.Items["UserEmail"]?.ToString();
        if (user.Email == currentUserEmail)
        {
            return Results.BadRequest(new { error = "Cannot delete your own account" });
        }

        // Удаляем пользователя
        dbContext.UserTokens.Remove(user);
        await dbContext.SaveChangesAsync();

        return Results.Ok(new
        {
            message = $"User {user.Email} successfully deleted",
            deletedUserId = id
        });
    }
    catch (Exception ex)
    {
        context.Response.StatusCode = 500;
        return Results.Json(new { error = $"Error deleting user: {ex.Message}" }, statusCode: 500);
    }
});

// Эндпоинт для деактивации/активации пользователя по ID (админы и модераторы)
app.MapPatch("/admin/users/{id}/status", async (int id, HttpContext context, AppDbContext dbContext) =>
{
    try
    {
        // Проверяем права доступа (админы и модераторы)
        if (!HasRequiredRole(context, UserRole.Admin, UserRole.Moderator))
        {
            context.Response.StatusCode = 403;
            await context.Response.WriteAsync("Forbidden: Only administrators and moderators can change user status");
            return;
        }

        // Читаем тело запроса
        context.Request.EnableBuffering();
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true);
        string jsonData = await reader.ReadToEndAsync();
        context.Request.Body.Position = 0;

        // Десериализуем JSON
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var statusUpdate = JsonSerializer.Deserialize<UserStatusUpdate>(jsonData, options);

        if (statusUpdate == null)
        {
            context.Response.StatusCode = 400;
            await context.Response.WriteAsync("Invalid status data");
            return;
        }

        // Ищем пользователя по ID
        var user = await dbContext.UserTokens.FindAsync(id);

        if (user == null)
        {
            context.Response.StatusCode = 404;
            await context.Response.WriteAsync($"User with ID {id} not found");
            return;
        }

        // Не позволяем изменять статус самого себя
        var currentUserEmail = context.Items["UserEmail"]?.ToString();
        if (user.Email == currentUserEmail)
        {
            context.Response.StatusCode = 400;
            await context.Response.WriteAsync("Cannot change your own account status");
            return;
        }

        // Обновляем статус
        user.IsActive = statusUpdate.IsActive;
        await dbContext.SaveChangesAsync();

        context.Response.StatusCode = 200;
        await context.Response.WriteAsync($"User {user.Email} status updated to {(statusUpdate.IsActive ? "active" : "inactive")}");
    }
    catch (Exception ex)
    {
        context.Response.StatusCode = 500;
        await context.Response.WriteAsync($"Error updating user status: {ex.Message}");
    }
});

// Эндпоинт для просмотра пользователей с фильтрацией по статусу (админы и модераторы)
app.MapGet("/admin/users", async (HttpContext context, AppDbContext dbContext) =>
{
    try
    {
        // Проверяем права доступа
        if (!HasRequiredRole(context, UserRole.Admin, UserRole.Moderator))
        {
            context.Response.StatusCode = 403;
            await context.Response.WriteAsync("Forbidden: Only administrators and moderators can view users");
            return;
        }

        // Получаем параметр из query string
        bool? isActive = null;
        if (context.Request.Query.TryGetValue("isActive", out var isActiveValue))
        {
            if (bool.TryParse(isActiveValue, out var parsedValue))
            {
                isActive = parsedValue;
            }
        }

        // Строим запрос с учетом фильтра
        var query = dbContext.UserTokens.AsQueryable();
        
        if (isActive.HasValue)
        {
            query = query.Where(u => u.IsActive == isActive.Value);
        }

        var users = await query
            .OrderBy(u => u.Email)
            .Select(u => new {
                u.Id,
                u.Email,
                u.Role,
                u.IsActive,
                u.CreatedAt,
                u.ValidUntil
            })
            .ToListAsync();

        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(users));
    }
    catch (Exception ex)
    {
        context.Response.StatusCode = 500;
        await context.Response.WriteAsync($"Error retrieving users: {ex.Message}");
    }
});

// Новый эндпоинт для логирования запросов
app.MapPost("/log", async (HttpContext context, AppDbContext dbContext) =>
{
    try
    {
        // Получаем email из контекста (был добавлен в middleware)
        if (!context.Items.TryGetValue("UserEmail", out var emailObj) || emailObj == null)
        {
            context.Response.StatusCode = 500;
            await context.Response.WriteAsync("User email not found in context");
            return;
        }

        string email = emailObj.ToString()!;

        // Читаем тело запроса
        context.Request.EnableBuffering();
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true);
        string jsonData = await reader.ReadToEndAsync();
        context.Request.Body.Position = 0;

        // Проверяем, что тело запроса не пустое
        if (string.IsNullOrWhiteSpace(jsonData) || jsonData == "{}")
        {
            context.Response.StatusCode = 400;
            await context.Response.WriteAsync("Request body is empty or contains only empty object");
            return;
        }

        // Проверяем, что JSON валидный
        try
        {
            JsonDocument.Parse(jsonData);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = 400;
            await context.Response.WriteAsync("Invalid JSON format");
            return;
        }

        // Создаем запись в истории
        var history = new RequestHistory
        {
            Email = email,
            RequestTime = DateTime.UtcNow,
            JsonData = jsonData
        };

        // Сохраняем в БД
        dbContext.RequestHistories.Add(history);
        await dbContext.SaveChangesAsync();

        context.Response.StatusCode = 200;
        await context.Response.WriteAsync("Request logged successfully");
    }
    catch (Exception ex)
    {
        context.Response.StatusCode = 500;
        await context.Response.WriteAsync($"Error: {ex.Message}");
    }
});

// Эндпоинты для просмотра данных из БД
app.MapGet("/view-history", async (AppDbContext dbContext) =>
{
    var history = await dbContext.RequestHistories
        .OrderByDescending(h => h.RequestTime)
        .ToListAsync();
    
    return Results.Ok(history);
});

//Просмотр истории конкретного пользователя по email
app.MapGet("/view-history/{email}", async (string email, AppDbContext dbContext) =>
{
    var history = await dbContext.RequestHistories
        .Where(h => h.Email == email)
        .OrderByDescending(h => h.RequestTime)
        .ToListAsync();
    
    var result = history.Select(h => new {
        h.Id,
        h.Email,
        h.RequestTime,
        JsonData = JsonSerializer.Deserialize<object>(h.JsonData)
    }); 

    return Results.Ok(result);
});

//Просмотр всех токенов
app.MapGet("/view-tokens", async (AppDbContext dbContext) =>
{
    var tokens = await dbContext.UserTokens.ToListAsync();
    return Results.Ok(tokens);
});

// Эндпоинт для проверки здоровья БД
app.MapGet("/db-info", async (AppDbContext dbContext) =>
{
    var historyCount = await dbContext.RequestHistories.CountAsync();
    var tokensCount = await dbContext.UserTokens.CountAsync();

    return Results.Ok(new
    {
        HistoryRecordsCount = historyCount,
        TokenRecordsCount = tokensCount,
        DatabasePath = "app.db"
    });
});

//Удаление записи
app.MapDelete("/delete-history/{id}", async (int id, AppDbContext dbContext, HttpContext context) =>
{
    try
    {
        //Проверка прав доступа (доступно админу и модератору)
        if (!HasRequiredRole(context, UserRole.Admin, UserRole.Moderator))
        {
            context.Response.StatusCode = 403;
            return Results.Forbid();
        }

        // Ищем запись по ID
        var historyItem = await dbContext.RequestHistories.FindAsync(id);

        if (historyItem == null)
        {
            return Results.NotFound(new { message = $"Запись с ID {id} не найдена" });
        }

        // Удаляем запись
        dbContext.RequestHistories.Remove(historyItem);
        await dbContext.SaveChangesAsync();

        return Results.Ok(new
        {
            message = $"Запись с ID {id} успешно удалена",
            deletedId = id
        });
    }
    catch (Exception ex)
    {
        context.Response.StatusCode = 500;
        return Results.Problem($"Ошибка при удалении записи: {ex.Message}");
    }
});


//Важная часть для работы 
//Создание задачи 
app.MapPost("/api/task/create", async (
    HttpContext context,
    RabbitMqProducer producer,
    AppDbContext db) =>
{
    // Читаем тело запроса
    context.Request.EnableBuffering();
    using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true);
    string jsonData = await reader.ReadToEndAsync();
    context.Request.Body.Position = 0;

    if (string.IsNullOrWhiteSpace(jsonData))
        return Results.BadRequest(new { error = "Request body is empty" });

    var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
    var taskParams = JsonSerializer.Deserialize<Dictionary<string, object>>(jsonData, options);

    if (taskParams == null)
        return Results.BadRequest(new { error = "Invalid JSON" });

    // Генерируем GUID
    Guid taskID = Guid.NewGuid();

    // Создаём запись в БД
    var task = new CommandTask
    {
        Id = taskID,
        Args = taskParams.ContainsKey("args") ? taskParams["args"]?.ToString() ?? "" : "",
        NumResults = taskParams.ContainsKey("numResults") ? Convert.ToInt32(taskParams["numResults"]) : 0,
        DepthLimit = taskParams.ContainsKey("depthLimit") ? Convert.ToInt32(taskParams["depthLimit"]) : 0,
        SearchEngine = taskParams.ContainsKey("searchEngine") ? Convert.ToInt32(taskParams["searchEngine"]) : 0,
    };

    db.CommandTasks.Add(task);
    await db.SaveChangesAsync();

    // Отправляем сообщение в RabbitMQ
    var queueMessage = new Dictionary<string, object>(taskParams)
    {
        ["taskID"] = taskID.ToString()
    };

    await producer.SendMessageAsync(queueMessage);

    return Results.Ok(new { taskID });
});

app.MapGet("/api/task/status", async (HttpContext context, IHttpClientFactory httpFactory) =>
{
    var logger = context.RequestServices.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("TaskStatusEndpoint");

    if (!context.Request.Query.TryGetValue("taskID", out var taskIdValues) || string.IsNullOrWhiteSpace(taskIdValues))
    {
        return Results.BadRequest(new { error = "taskID query parameter is required" });
    }

    var taskId = taskIdValues.ToString();

    var statusUrlBase = "http://localhost:5000/status?taskID=";
    var fullUrl = statusUrlBase + Uri.EscapeDataString(taskId);

    try
    {
        var client = httpFactory.CreateClient("statusClient");
        var response = await client.GetAsync(fullUrl);

        var content = await response.Content.ReadAsStringAsync();

        // Пробрасываем статус-код и тело
        return Results.Content(content, response.Content.Headers.ContentType?.ToString() ?? "application/json", statusCode: (int)response.StatusCode);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to query status service at {url}", fullUrl);
        return Results.Problem(detail: $"Failed to query status service: {ex.Message}", statusCode: 500);
    }
});


app.Run();

