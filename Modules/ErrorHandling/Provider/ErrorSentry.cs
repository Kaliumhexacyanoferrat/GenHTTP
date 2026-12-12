using System.Runtime.CompilerServices;

using GenHTTP.Api.Content;
using GenHTTP.Api.Infrastructure;
using GenHTTP.Api.Protocol;

namespace GenHTTP.Modules.ErrorHandling.Provider;

public sealed class ErrorSentry<T> : IConcern where T : Exception
{

    #region Get-/Setters

    public IHandler Content { get; }

    private IErrorMapper<T> ErrorHandler { get; }

    #endregion

    #region Initialization

    public ErrorSentry(IHandler content, IErrorMapper<T> errorHandler)
    {
        Content = content;

        ErrorHandler = errorHandler;
    }

    #endregion

    #region Functionality

    public ValueTask PrepareAsync(IServer server) => Content.PrepareAsync(server);

    public async ValueTask<IResponse?> HandleAsync(IRequest request)
    {
        var eagerRequired = request.HasBody;

        var eagerAccepted = (eagerRequired) ? request.Header.Headers.GetEntry(KnownHeaders.Accept) : null;

        try
        {
            var response = await Content.HandleAsync(request);

            if (response is null)
            {
                return await ErrorHandler.GetNotFound(request, Content, GetAccepted(request, eagerRequired, eagerAccepted));
            }

            return response;
        }
        catch (T e)
        {
            return await ErrorHandler.Map(request, Content, e, GetAccepted(request, eagerRequired, eagerAccepted));
        }
    }
    
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ByteString? GetAccepted(IRequest request, bool eagerRequired, ByteString? eagerAccepted)
    {
        if (eagerRequired)
        {
            return eagerAccepted;
        }
        
        return request.Header.Headers.GetEntry(KnownHeaders.Accept);
    }

    #endregion

}
