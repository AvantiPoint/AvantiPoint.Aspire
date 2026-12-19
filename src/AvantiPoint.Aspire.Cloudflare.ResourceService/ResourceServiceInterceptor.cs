using Grpc.Core;
using Grpc.Core.Interceptors;

namespace AvantiPoint.Aspire.Cloudflare.ResourceService;

// Authorize all RPC shapes, even disabled terminal and upload methods. A token authenticates
// one Dashboard process; the Dashboard does not forward an individual user's identity.
internal sealed class ResourceServiceInterceptor(ResourceServerOptions options) : Interceptor
{
    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request,
        ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation) =>
        Invoke(context, () => continuation(request, context));

    public override Task ServerStreamingServerHandler<TRequest, TResponse>(TRequest request,
        IServerStreamWriter<TResponse> responseStream, ServerCallContext context,
        ServerStreamingServerMethod<TRequest, TResponse> continuation) =>
        Invoke(context, () => continuation(request, responseStream, context));

    public override Task DuplexStreamingServerHandler<TRequest, TResponse>(IAsyncStreamReader<TRequest> requestStream,
        IServerStreamWriter<TResponse> responseStream, ServerCallContext context,
        DuplexStreamingServerMethod<TRequest, TResponse> continuation) =>
        Invoke(context, () => continuation(requestStream, responseStream, context));

    public override Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(IAsyncStreamReader<TRequest> requestStream,
        ServerCallContext context, ClientStreamingServerMethod<TRequest, TResponse> continuation) =>
        Invoke(context, () => continuation(requestStream, context));

    private async Task<T> Invoke<T>(ServerCallContext context, Func<Task<T>> action)
    {
        T? response = default;
        await RunAsync(context, async () => { response = await action(); });
        return response!;
    }

    private Task Invoke(ServerCallContext context, Func<Task> action) => RunAsync(context, action);

    private async Task RunAsync(ServerCallContext context, Func<Task> action)
    {
        if (!options.Authenticated(context.RequestHeaders))
            throw new RpcException(new(StatusCode.Unauthenticated, "Invalid Resource Service credentials."));
        try
        {
            await action();
        }
        catch (RpcException)
        {
            throw;
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new(StatusCode.Cancelled, "Subscription cancelled."));
        }
        catch (Exception)
        {
            // Detailed provider errors may include URLs or credential values.
            throw new RpcException(new(StatusCode.Unavailable, "Live resource data is temporarily unavailable."));
        }
    }
}
