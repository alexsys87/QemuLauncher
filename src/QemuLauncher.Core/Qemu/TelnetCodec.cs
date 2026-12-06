namespace QemuLauncher.Core.Qemu;

/// <summary>
/// The server side of the Telnet protocol (RFC 854/855) as far as a serial console needs it: Telnet
/// commands are removed from what the client types, option requests are answered (the server echoes and
/// suppresses go-ahead, everything else is refused), and the end of a line the client sends (CR LF or
/// CR NUL) becomes the single CR a serial terminal sends for Enter.
/// </summary>
public sealed class TelnetCodec
{
    public const byte Iac = 255;
    public const byte Dont = 254;
    public const byte Do = 253;
    public const byte Wont = 252;
    public const byte Will = 251;
    public const byte Sb = 250;
    public const byte InterruptProcess = 244;
    public const byte Se = 240;

    public const byte OptionBinary = 0;
    public const byte OptionEcho = 1;
    public const byte OptionSuppressGoAhead = 3;

    private readonly HashSet<byte> _local = [OptionEcho, OptionSuppressGoAhead];
    private readonly HashSet<byte> _remote = [];

    // Options of the greeting not answered yet: the client's DO/DONT is the answer and gets none.
    private readonly HashSet<byte> _offered = [OptionEcho, OptionSuppressGoAhead];
    private State _state;
    private byte _command;

    private enum State
    {
        Data,
        AfterCr,
        Command,
        Option,
        Subnegotiation,
        SubnegotiationIac,
    }

    /// <summary>
    /// What the server sends when a client connects: it echoes what the client types (so the client turns
    /// its local echo off; the guest echoes) and does not use go-ahead.
    /// </summary>
    public static byte[] Greeting { get; } = [Iac, Will, OptionEcho, Iac, Will, OptionSuppressGoAhead];

    /// <summary>Output for the client: 0xFF bytes are doubled (IAC IAC).</summary>
    public static byte[] Escape(ReadOnlySpan<byte> data)
    {
        int count = data.Count(Iac);
        if (count == 0)
        {
            return data.ToArray();
        }

        var result = new byte[data.Length + count];
        int j = 0;
        foreach (byte b in data)
        {
            result[j++] = b;
            if (b == Iac)
            {
                result[j++] = Iac;
            }
        }

        return result;
    }

    /// <summary>
    /// Decodes bytes received from the client (in any pieces: a command may be split between calls).
    /// Returns the data for the guest; <paramref name="reply"/> gets the answers to option requests.
    /// </summary>
    public byte[] Decode(ReadOnlySpan<byte> input, List<byte> reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        var data = new List<byte>(input.Length);
        foreach (byte b in input)
        {
            switch (_state)
            {
                case State.AfterCr:
                    _state = State.Data;
                    if (b is (byte)'\n' or 0)
                    {
                        break;
                    }

                    goto case State.Data;

                case State.Data:
                    if (b == Iac)
                    {
                        _state = State.Command;
                    }
                    else
                    {
                        data.Add(b);
                        if (b == (byte)'\r')
                        {
                            _state = State.AfterCr;
                        }
                    }

                    break;

                case State.Command:
                    _state = State.Data;
                    switch (b)
                    {
                        case Iac:
                            data.Add(Iac);
                            break;
                        case Will or Wont or Do or Dont:
                            _command = b;
                            _state = State.Option;
                            break;
                        case Sb:
                            _state = State.Subnegotiation;
                            break;
                        case InterruptProcess:
                            data.Add(3); // Ctrl+C
                            break;
                    }

                    // NOP, Data Mark, Break, Abort Output, Are You There, Erase Character/Line, Go Ahead: ignored.
                    break;

                case State.Option:
                    _state = State.Data;
                    Negotiate(_command, b, reply);
                    break;

                case State.Subnegotiation:
                    if (b == Iac)
                    {
                        _state = State.SubnegotiationIac;
                    }

                    break;

                case State.SubnegotiationIac:
                    // Window size, terminal type and the like are not needed: skipped up to IAC SE.
                    _state = b == Se ? State.Data : State.Subnegotiation;
                    break;
            }
        }

        return [.. data];
    }

    /// <summary>
    /// Answers an option request without loops (RFC 1143 in short): a request for the state an option
    /// already has gets no answer.
    /// </summary>
    private void Negotiate(byte command, byte option, List<byte> reply)
    {
        if (command is Do or Dont && _offered.Remove(option))
        {
            if (command == Dont)
            {
                _local.Remove(option);
            }

            return;
        }

        switch (command)
        {
            case Do when !_local.Contains(option):
                if (option is OptionEcho or OptionSuppressGoAhead or OptionBinary)
                {
                    _local.Add(option);
                    reply.AddRange([Iac, Will, option]);
                }
                else
                {
                    reply.AddRange([Iac, Wont, option]);
                }

                break;
            case Dont when _local.Remove(option):
                reply.AddRange([Iac, Wont, option]);
                break;
            case Will when !_remote.Contains(option):
                if (option is OptionSuppressGoAhead or OptionBinary)
                {
                    _remote.Add(option);
                    reply.AddRange([Iac, Do, option]);
                }
                else
                {
                    reply.AddRange([Iac, Dont, option]);
                }

                break;
            case Wont when _remote.Remove(option):
                reply.AddRange([Iac, Dont, option]);
                break;
        }
    }
}
