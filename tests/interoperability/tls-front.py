"""TEST ONLY. TLS 1.3 server for EngineHost: decrypts and forwards to the engine on loopback.

usage: tls-front.py <work folder>
"""
import asyncio
import os
import pathlib
import ssl
import sys

work = pathlib.Path(sys.argv[1])


async def pump(reader, writer):
    try:
        while data := await reader.read(65536):
            writer.write(data)
            await writer.drain()
    except (OSError, ssl.SSLError):
        pass
    finally:
        writer.close()


async def main():
    while not (work / "engine.port").exists():
        await asyncio.sleep(0.1)
    engine = int((work / "engine.port").read_text())
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_3
    context.set_alpn_protocols(["fwp/1"])
    context.load_cert_chain(work / "tls.pem")

    async def serve(reader, writer):
        tls = writer.get_extra_info("ssl_object")
        print("front:", tls.version(), tls.selected_alpn_protocol(), flush=True)
        inner_reader, inner_writer = await asyncio.open_connection("127.0.0.1", engine)
        await asyncio.gather(pump(reader, inner_writer), pump(inner_reader, writer))

    server = await asyncio.start_server(serve, "127.0.0.1", 0, ssl=context)
    (work / "tls.port.new").write_text(str(server.sockets[0].getsockname()[1]))
    os.replace(work / "tls.port.new", work / "tls.port")
    await server.serve_forever()


asyncio.run(main())
