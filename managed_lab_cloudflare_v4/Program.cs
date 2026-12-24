using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = Limits.MaxUploadBytes;
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);
    options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(5);
});
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = Limits.MaxUploadBytes;
    options.ValueLengthLimit = 1024 * 1024;
});

var app = builder.Build();
var configuredApiKey = builder.Configuration["DECOMPILER_API_KEY"] ?? string.Empty;
app.Use(async (context, next) =>
{
    if ((context.Request.Path.StartsWithSegments("/api/decompile") || context.Request.Path.StartsWithSegments("/api/inspect")) && !string.IsNullOrWhiteSpace(configuredApiKey))
    {
        var supplied = context.Request.Headers["X-Api-Key"].FirstOrDefault() ?? string.Empty;
        var expectedBytes = System.Text.Encoding.UTF8.GetBytes(configuredApiKey);
        var suppliedBytes = System.Text.Encoding.UTF8.GetBytes(supplied);
        if (expectedBytes.Length != suppliedBytes.Length ||
            !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "API 키가 올바르지 않습니다. 호스팅 설정에 등록한 키를 입력해 주세요." });
            return;
        }
    }
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/health", () => Results.Ok(new
{
    ok = true,
    engine = "ILSpy / ICSharpCode.Decompiler",
    packageVersion = "11.3.0.10298",
    server = ".NET 10",
    uploadLimitMb = Limits.MaxUploadBytes / 1024 / 1024,
    requiresApiKey = !string.IsNullOrWhiteSpace(configuredApiKey),
    note = "Uploaded assemblies are processed in a temporary workspace and deleted after the request."
}));

app.MapPost("/api/inspect/types", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    try
    {
        var form = await request.ReadFormAsync(cancellationToken);
        var upload = form.Files.GetFile("assembly") ?? form.Files.FirstOrDefault();
        if (upload is null || upload.Length == 0)
            return Results.BadRequest(new { error = "Managed.zip 또는 DLL 파일을 선택해 주세요." });

        var query = (form["query"].FirstOrDefault() ?? string.Empty).Trim();
        var limitRaw = form["limit"].FirstOrDefault();
        var limit = int.TryParse(limitRaw, out var parsedLimit) ? Math.Clamp(parsedLimit, 1, 1500) : 250;
        await using var workspace = await AssemblyWorkspace.CreateAsync(upload, form.Files, cancellationToken);
        var assemblyPath = workspace.FindAssembly(form["assemblyName"].FirstOrDefault());
        if (assemblyPath is null)
            return Results.UnprocessableEntity(new { error = "ZIP 또는 업로드 파일에서 관리 DLL을 찾지 못했습니다." });

        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream, PEStreamOptions.PrefetchMetadata);
        if (!peReader.HasMetadata)
            return Results.UnprocessableEntity(new { error = "선택한 파일에 .NET 메타데이터가 없습니다." });
        var metadata = peReader.GetMetadataReader();
        var items = new List<object>();
        var matchCount = 0;
        foreach (var typeHandle in metadata.TypeDefinitions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var type = metadata.GetTypeDefinition(typeHandle);
            var name = metadata.GetString(type.Name);
            if (name == "<Module>") continue;
            var fullName = GetMetadataTypeName(metadata, typeHandle);
            if (!string.IsNullOrEmpty(query) &&
                !fullName.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            matchCount++;
            if (items.Count < limit)
            {
                items.Add(new
                {
                    name,
                    fullName,
                    methodCount = type.GetMethods().Count(),
                    fieldCount = type.GetFields().Count(),
                    token = "0x" + MetadataTokens.GetToken(typeHandle).ToString("X8")
                });
            }
        }

        return Results.Ok(new
        {
            success = true,
            assembly = Path.GetFileName(assemblyPath),
            query,
            totalMatches = matchCount,
            returned = items.Count,
            limit,
            truncated = matchCount > items.Count,
            types = items
        });
    }
    catch (InvalidDataException ex)
    {
        return Results.UnprocessableEntity(new { error = ex.Message });
    }
    catch (BadImageFormatException)
    {
        return Results.UnprocessableEntity(new { error = "선택한 파일은 지원되는 .NET 관리 어셈블리가 아닙니다." });
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Type catalog inspection failed");
        return Results.Problem(title: "클래스 목록 분석 실패", detail: SafeError(ex), statusCode: 422);
    }
});

app.MapPost("/api/inspect/methods", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    try
    {
        var form = await request.ReadFormAsync(cancellationToken);
        var upload = form.Files.GetFile("assembly") ?? form.Files.FirstOrDefault();
        if (upload is null || upload.Length == 0)
            return Results.BadRequest(new { error = "Managed.zip 또는 DLL 파일을 선택해 주세요." });
        var typeName = (form["typeName"].FirstOrDefault() ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(typeName))
            return Results.BadRequest(new { error = "클래스 전체 이름을 입력해 주세요." });

        await using var workspace = await AssemblyWorkspace.CreateAsync(upload, form.Files, cancellationToken);
        var assemblyPath = workspace.FindAssembly(form["assemblyName"].FirstOrDefault());
        if (assemblyPath is null)
            return Results.UnprocessableEntity(new { error = "ZIP 또는 업로드 파일에서 관리 DLL을 찾지 못했습니다." });

        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream, PEStreamOptions.PrefetchMetadata);
        if (!peReader.HasMetadata)
            return Results.UnprocessableEntity(new { error = "선택한 파일에 .NET 메타데이터가 없습니다." });
        var metadata = peReader.GetMetadataReader();
        var typeHandle = FindTypeDefinition(metadata, typeName);
        if (typeHandle.IsNil)
            return Results.NotFound(new { error = $"'{typeName}' 클래스를 찾지 못했습니다." });

        var typeDefinition = metadata.GetTypeDefinition(typeHandle);
        var provider = new MetadataTypeNameProvider();
        var overloadCounters = new Dictionary<string, int>(StringComparer.Ordinal);
        var methods = new List<object>();
        foreach (var methodHandle in typeDefinition.GetMethods())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var method = metadata.GetMethodDefinition(methodHandle);
            var methodName = metadata.GetString(method.Name);
            var overloadIndex = overloadCounters.TryGetValue(methodName, out var currentIndex) ? currentIndex : 0;
            overloadCounters[methodName] = overloadIndex + 1;
            string signature;
            string returnType;
            string[] parameterTypes;
            try
            {
                var decoded = method.DecodeSignature(provider, genericContext: (object?)null);
                returnType = decoded.ReturnType;
                parameterTypes = decoded.ParameterTypes.ToArray();
                var genericSuffix = decoded.GenericParameterCount > 0
                    ? "<" + string.Join(", ", Enumerable.Range(0, decoded.GenericParameterCount).Select(i => "T" + i)) + ">"
                    : string.Empty;
                signature = $"{returnType} {methodName}{genericSuffix}({string.Join(", ", parameterTypes)})";
            }
            catch
            {
                returnType = "?";
                parameterTypes = Array.Empty<string>();
                signature = methodName + "(signature unavailable)";
            }

            var token = MetadataTokens.GetToken(methodHandle);
            methods.Add(new
            {
                name = methodName,
                signature,
                returnType,
                parameterTypes,
                overloadIndex,
                token = "0x" + token.ToString("X8"),
                rva = method.RelativeVirtualAddress,
                access = GetMethodAccess(method.Attributes),
                isStatic = (method.Attributes & MethodAttributes.Static) != 0,
                isVirtual = (method.Attributes & MethodAttributes.Virtual) != 0,
                isAbstract = (method.Attributes & MethodAttributes.Abstract) != 0
            });
        }

        return Results.Ok(new
        {
            success = true,
            assembly = Path.GetFileName(assemblyPath),
            typeName = GetMetadataTypeName(metadata, typeHandle),
            token = "0x" + MetadataTokens.GetToken(typeHandle).ToString("X8"),
            methodCount = methods.Count,
            methods
        });
    }
    catch (InvalidDataException ex)
    {
        return Results.UnprocessableEntity(new { error = ex.Message });
    }
    catch (BadImageFormatException)
    {
        return Results.UnprocessableEntity(new { error = "선택한 파일은 지원되는 .NET 관리 어셈블리가 아닙니다." });
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Method catalog inspection failed");
        return Results.Problem(title: "메서드 목록 분석 실패", detail: SafeError(ex), statusCode: 422);
    }
});

app.MapPost("/api/decompile/type", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    try
    {
        var form = await request.ReadFormAsync(cancellationToken);
        var upload = form.Files.GetFile("assembly") ?? form.Files.FirstOrDefault();
        if (upload is null || upload.Length == 0)
            return Results.BadRequest(new { error = "Managed.zip 또는 DLL 파일을 선택해 주세요." });

        var typeName = (form["typeName"].FirstOrDefault() ?? "").Trim();
        if (string.IsNullOrWhiteSpace(typeName))
            return Results.BadRequest(new { error = "복원할 클래스의 전체 이름을 입력해 주세요." });

        await using var workspace = await AssemblyWorkspace.CreateAsync(upload, form.Files, cancellationToken);
        var assemblyPath = workspace.FindAssembly(form["assemblyName"].FirstOrDefault());
        if (assemblyPath is null)
            return Results.UnprocessableEntity(new { error = "ZIP 또는 업로드 파일에서 관리 DLL을 찾지 못했습니다." });

        var source = DecompileType(assemblyPath, typeName, workspace.DirectoryPath);
        return Results.Ok(new
        {
            success = true,
            engine = "ILSpy / ICSharpCode.Decompiler 11.3.0.10298",
            assembly = Path.GetFileName(assemblyPath),
            typeName,
            source,
            sourceLength = source.Length,
            dependenciesFound = workspace.DllFiles.Count - 1,
            temporaryFilesDeletedAfterResponse = true
        });
    }
    catch (InvalidDataException ex)
    {
        return Results.UnprocessableEntity(new { error = ex.Message });
    }
    catch (BadImageFormatException)
    {
        return Results.UnprocessableEntity(new { error = "선택한 파일은 지원되는 .NET 관리 어셈블리가 아닙니다. 네이티브 DLL인지 확인해 주세요." });
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Type decompilation failed");
        return Results.Problem(title: "C# 디컴파일 실패", detail: SafeError(ex), statusCode: 422);
    }
});

app.MapPost("/api/decompile/method", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    try
    {
        var form = await request.ReadFormAsync(cancellationToken);
        var upload = form.Files.GetFile("assembly") ?? form.Files.FirstOrDefault();
        if (upload is null || upload.Length == 0)
            return Results.BadRequest(new { error = "Managed.zip 또는 DLL 파일을 선택해 주세요." });

        var typeName = (form["typeName"].FirstOrDefault() ?? "").Trim();
        var methodName = (form["methodName"].FirstOrDefault() ?? "").Trim();
        var overloadRaw = form["overloadIndex"].FirstOrDefault();
        var overloadIndex = int.TryParse(overloadRaw, out var parsed) ? parsed : 0;
        if (string.IsNullOrWhiteSpace(typeName) || string.IsNullOrWhiteSpace(methodName))
            return Results.BadRequest(new { error = "클래스 이름과 메서드 이름을 모두 입력해 주세요." });
        if (overloadIndex < 0 || overloadIndex > 100)
            return Results.BadRequest(new { error = "오버로드 번호는 0부터 100 사이여야 합니다." });

        await using var workspace = await AssemblyWorkspace.CreateAsync(upload, form.Files, cancellationToken);
        var assemblyPath = workspace.FindAssembly(form["assemblyName"].FirstOrDefault());
        if (assemblyPath is null)
            return Results.UnprocessableEntity(new { error = "ZIP 또는 업로드 파일에서 관리 DLL을 찾지 못했습니다." });

        var result = DecompileMethod(assemblyPath, typeName, methodName, overloadIndex, workspace.DirectoryPath);
        return Results.Ok(new
        {
            success = true,
            engine = "ILSpy / ICSharpCode.Decompiler 11.3.0.10298",
            assembly = Path.GetFileName(assemblyPath),
            typeName,
            methodName,
            overloadIndex,
            overloadCount = result.OverloadCount,
            metadataToken = result.MetadataToken,
            source = result.Source,
            sourceLength = result.Source.Length,
            dependenciesFound = workspace.DllFiles.Count - 1,
            temporaryFilesDeletedAfterResponse = true
        });
    }
    catch (InvalidDataException ex)
    {
        return Results.UnprocessableEntity(new { error = ex.Message });
    }
    catch (BadImageFormatException)
    {
        return Results.UnprocessableEntity(new { error = "선택한 파일은 지원되는 .NET 관리 어셈블리가 아닙니다." });
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Method decompilation failed");
        return Results.Problem(title: "메서드 디컴파일 실패", detail: SafeError(ex), statusCode: 422);
    }
});

app.MapGet("/api", () => Results.Ok(new
{
    name = "Managed Lab",
    endpoints = new[] { "GET /api/health", "POST /api/inspect/types", "POST /api/inspect/methods", "POST /api/decompile/type", "POST /api/decompile/method" }
}));

app.Run();

static string DecompileType(string assemblyPath, string typeName, string searchDirectory)
{
    var resolver = new UniversalAssemblyResolver(assemblyPath, throwOnError: false, targetFramework: null);
    resolver.AddSearchDirectory(searchDirectory);
    var decompiler = new CSharpDecompiler(assemblyPath, resolver, new DecompilerSettings());
    return decompiler.DecompileTypeAsString(new FullTypeName(typeName));
}

static (string Source, int OverloadCount, string MetadataToken) DecompileMethod(
    string assemblyPath, string typeName, string methodName, int overloadIndex, string searchDirectory)
{
    MethodDefinitionHandle selected = default;
    var matches = new List<MethodDefinitionHandle>();

    using (var stream = File.OpenRead(assemblyPath))
    using (var peReader = new PEReader(stream, PEStreamOptions.PrefetchMetadata))
    {
        if (!peReader.HasMetadata)
            throw new BadImageFormatException();

        var metadata = peReader.GetMetadataReader();
        foreach (var typeHandle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(typeHandle);
            var ns = metadata.GetString(type.Namespace);
            var name = metadata.GetString(type.Name);
            var fullName = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
            if (!string.Equals(fullName, typeName, StringComparison.Ordinal) &&
                !string.Equals(name, typeName, StringComparison.Ordinal))
                continue;

            foreach (var methodHandle in type.GetMethods())
            {
                var method = metadata.GetMethodDefinition(methodHandle);
                if (string.Equals(metadata.GetString(method.Name), methodName, StringComparison.Ordinal))
                    matches.Add(methodHandle);
            }
            break;
        }

        if (matches.Count == 0)
            throw new InvalidDataException($"'{typeName}::{methodName}' 메서드를 찾지 못했습니다. 대소문자와 클래스 전체 이름을 확인해 주세요.");
        if (overloadIndex >= matches.Count)
            throw new InvalidDataException($"요청한 오버로드 번호가 범위를 벗어났습니다. 이 메서드의 오버로드 수는 {matches.Count}개입니다.");

        selected = matches[overloadIndex];
        var token = MetadataTokens.GetToken(selected);
        var resolver = new UniversalAssemblyResolver(assemblyPath, throwOnError: false, targetFramework: null);
        resolver.AddSearchDirectory(searchDirectory);
        var decompiler = new CSharpDecompiler(assemblyPath, resolver, new DecompilerSettings());
        var source = decompiler.DecompileAsString((EntityHandle)selected);
        return (source, matches.Count, "0x" + token.ToString("X8"));
    }
}

static TypeDefinitionHandle FindTypeDefinition(MetadataReader metadata, string requestedName)
{
    foreach (var handle in metadata.TypeDefinitions)
    {
        var type = metadata.GetTypeDefinition(handle);
        var fullName = GetMetadataTypeName(metadata, handle);
        var simpleName = metadata.GetString(type.Name);
        if (string.Equals(fullName, requestedName, StringComparison.Ordinal) ||
            string.Equals(simpleName, requestedName, StringComparison.Ordinal))
            return handle;
    }
    return default;
}

static string GetMetadataTypeName(MetadataReader metadata, TypeDefinitionHandle handle)
{
    var type = metadata.GetTypeDefinition(handle);
    var name = metadata.GetString(type.Name);
    var declaringType = type.GetDeclaringType();
    if (!declaringType.IsNil)
        return GetMetadataTypeName(metadata, declaringType) + "+" + name;
    var ns = metadata.GetString(type.Namespace);
    return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
}

static string GetMethodAccess(MethodAttributes attributes)
{
    return (attributes & MethodAttributes.MemberAccessMask) switch
    {
        MethodAttributes.Private => "private",
        MethodAttributes.FamANDAssem => "private protected",
        MethodAttributes.Assembly => "internal",
        MethodAttributes.Family => "protected",
        MethodAttributes.FamORAssem => "protected internal",
        MethodAttributes.Public => "public",
        _ => "private"
    };
}


static string SafeError(Exception ex)
{
    var message = ex.GetBaseException().Message;
    if (message.Length > 1200) message = message[..1200] + "…";
    return message;
}

sealed class AssemblyWorkspace : IAsyncDisposable
{
    public string DirectoryPath { get; }
    public List<string> DllFiles { get; } = new();

    private AssemblyWorkspace()
    {
        DirectoryPath = Path.Combine(Path.GetTempPath(), "managed-lab-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
    }

    public static async Task<AssemblyWorkspace> CreateAsync(
        IFormFile primary, IFormFileCollection allFiles, CancellationToken cancellationToken)
    {
        var workspace = new AssemblyWorkspace();
        try
        {
            if (primary.Length > Limits.MaxUploadBytes)
                throw new InvalidDataException("업로드 파일이 150MB 제한을 초과했습니다.");

            var extension = Path.GetExtension(primary.FileName).ToLowerInvariant();
            if (extension == ".zip")
            {
                await workspace.ExtractDllsAsync(primary, cancellationToken);
            }
            else if (extension == ".dll")
            {
                await workspace.SaveDllAsync(primary, cancellationToken);
            }
            else
            {
                throw new InvalidDataException(".zip 또는 .dll 파일만 지원합니다.");
            }

            foreach (var dependency in allFiles.Where(f => f.Name == "dependencies" && f.Length > 0))
            {
                if (!string.Equals(Path.GetExtension(dependency.FileName), ".dll", StringComparison.OrdinalIgnoreCase))
                    continue;
                await workspace.SaveDllAsync(dependency, cancellationToken);
            }

            if (workspace.DllFiles.Count == 0)
                throw new InvalidDataException("ZIP 안에서 DLL 파일을 찾지 못했습니다.");
            return workspace;
        }
        catch
        {
            await workspace.DisposeAsync();
            throw;
        }
    }

    public string? FindAssembly(string? requestedName)
    {
        if (!string.IsNullOrWhiteSpace(requestedName))
        {
            var requested = DllFiles.FirstOrDefault(p => string.Equals(Path.GetFileName(p), Path.GetFileName(requestedName), StringComparison.OrdinalIgnoreCase));
            if (requested is not null) return requested;
        }
        return DllFiles.FirstOrDefault(p => string.Equals(Path.GetFileName(p), "Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase))
            ?? DllFiles.FirstOrDefault();
    }

    private async Task ExtractDllsAsync(IFormFile zipFile, CancellationToken cancellationToken)
    {
        long expanded = 0;
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var uploadStream = zipFile.OpenReadStream();
        using var archive = new ZipArchive(uploadStream, ZipArchiveMode.Read, leaveOpen: false);
        if (archive.Entries.Count > Limits.MaxArchiveEntries)
            throw new InvalidDataException($"ZIP 내부 파일 수가 {Limits.MaxArchiveEntries}개 제한을 초과했습니다.");

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || entry.Name.Length == 0)
                continue;
            expanded += entry.Length;
            if (expanded > Limits.MaxExpandedBytes)
                throw new InvalidDataException("압축 해제 후 DLL 총 용량이 500MB 제한을 초과했습니다.");
            var safeName = Path.GetFileName(entry.Name);
            if (string.IsNullOrWhiteSpace(safeName)) continue;
            safeName = MakeUniqueName(safeName, usedNames);
            var destination = Path.Combine(DirectoryPath, safeName);
            await using var input = entry.Open();
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await input.CopyToAsync(output, cancellationToken);
            DllFiles.Add(destination);
        }
    }

    private async Task SaveDllAsync(IFormFile file, CancellationToken cancellationToken)
    {
        if (file.Length > Limits.MaxUploadBytes)
            throw new InvalidDataException("개별 DLL 파일이 150MB 제한을 초과했습니다.");
        var name = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(name)) name = "uploaded.dll";
        var existing = DllFiles.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (existing.Contains(name)) name = Path.GetFileNameWithoutExtension(name) + "-dependency-" + DllFiles.Count + ".dll";
        var destination = Path.Combine(DirectoryPath, name);
        await using var input = file.OpenReadStream();
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await input.CopyToAsync(output, cancellationToken);
        DllFiles.Add(destination);
    }

    private static string MakeUniqueName(string name, HashSet<string> used)
    {
        if (used.Add(name)) return name;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        var index = 2;
        string candidate;
        do { candidate = $"{stem}-{index++}{ext}"; } while (!used.Add(candidate));
        return candidate;
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, recursive: true);
        }
        catch { /* best-effort temp cleanup */ }
        return ValueTask.CompletedTask;
    }
}

sealed class MetadataTypeNameProvider : ISignatureTypeProvider<string, object?>
{
    public string GetArrayType(string elementType, ArrayShape shape)
    {
        var dimensions = shape.Rank <= 1 ? "" : new string(',', shape.Rank - 1);
        return elementType + "[" + dimensions + "]";
    }

    public string GetByReferenceType(string elementType) => elementType + "&";

    public string GetFunctionPointerType(MethodSignature<string> signature) => "delegate*";

    public string GetGenericInstantiation(string genericType, System.Collections.Immutable.ImmutableArray<string> typeArguments)
        => genericType + "<" + string.Join(", ", typeArguments) + ">";

    public string GetGenericMethodParameter(object? genericContext, int index) => "!!" + index;

    public string GetGenericTypeParameter(object? genericContext, int index) => "!" + index;

    public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;

    public string GetPinnedType(string elementType) => elementType;

    public string GetPointerType(string elementType) => elementType + "*";

    public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode switch
    {
        PrimitiveTypeCode.Void => "void",
        PrimitiveTypeCode.Boolean => "bool",
        PrimitiveTypeCode.Char => "char",
        PrimitiveTypeCode.SByte => "sbyte",
        PrimitiveTypeCode.Byte => "byte",
        PrimitiveTypeCode.Int16 => "short",
        PrimitiveTypeCode.UInt16 => "ushort",
        PrimitiveTypeCode.Int32 => "int",
        PrimitiveTypeCode.UInt32 => "uint",
        PrimitiveTypeCode.Int64 => "long",
        PrimitiveTypeCode.UInt64 => "ulong",
        PrimitiveTypeCode.Single => "float",
        PrimitiveTypeCode.Double => "double",
        PrimitiveTypeCode.String => "string",
        PrimitiveTypeCode.Object => "object",
        PrimitiveTypeCode.IntPtr => "nint",
        PrimitiveTypeCode.UIntPtr => "nuint",
        PrimitiveTypeCode.TypedReference => "TypedReference",
        _ => typeCode.ToString()
    };

    public string GetSZArrayType(string elementType) => elementType + "[]";

    public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        => GetDefinitionName(reader, handle);

    private static string GetDefinitionName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        var name = reader.GetString(type.Name);
        var declaringType = type.GetDeclaringType();
        if (!declaringType.IsNil)
            return GetDefinitionName(reader, declaringType) + "+" + name;
        var ns = reader.GetString(type.Namespace);
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }

    public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
    {
        var type = reader.GetTypeReference(handle);
        var name = reader.GetString(type.Name);
        var ns = reader.GetString(type.Namespace);
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }

    public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
}

