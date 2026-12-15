namespace FaceAttendance.Api.Features.Shared;

// Semua galat API memakai format standar RFC 9457 "Problem Details" (Content-Type application/problem+json):
//   {"type":"https://tools.ietf.org/html/rfc9110#section-15.5.2","title":"unauthorized","status":401,"error":"unauthorized"}
// Kunci "error" berisi kode pendek yang dibaca Edge dan frontend; frontend menerjemahkannya ke kalimat.
// Server tidak mengirim kalimat bahasa manusia.
public static class ApiErrors
{
    public static IResult Error(string code, int status) =>
        Results.Problem(statusCode: status,
        title: code,
        extensions: new Dictionary<string, object?> { ["error"] = code });

    public static IResult BadRequest(string code) => Error(code, StatusCodes.Status400BadRequest);
    public static IResult NotFound() => Error("not_found", StatusCodes.Status404NotFound);
    public static IResult Conflict(string code) => Error(code, StatusCodes.Status409Conflict);
}
