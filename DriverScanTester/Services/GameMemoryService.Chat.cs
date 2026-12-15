using System.Buffers.Binary;
using System.Text;
using DriverScanTester.Models;
using Layout = DriverScanTester.BotConstants.Chat;

namespace DriverScanTester.Services
{
    public partial class GameMemoryService
    {
        public bool TryReadChatSnapshot(out ChatSnapshot snapshot)
        {
            snapshot = null!;
            if (_pid == 0 || _moduleBase == 0)
                return false;

            var pointer = new byte[Layout.PointerSize];
            var header = new byte[Layout.HeaderSize];
            if (!ReadPointer32(_moduleBase + UiWindowMOffset, out uint manager)
                || !ReadPointer32((ulong)manager + Layout.WindowOffset, out uint chat)
                || !ReadExact((ulong)chat + Layout.HistoryOffset, header))
                return false;

            uint map = Word(header, Layout.MapOffset);
            uint slots = Word(header, Layout.MapSlotCountOffset);
            uint first = Word(header, Layout.FirstIndexOffset);
            uint count = Word(header, Layout.MessageCountOffset);
            if (slots > Layout.MaxMapSlots || count > slots * Layout.RecordsPerBlock
                || (slots == 0) != (map == 0) || (map != 0 && !ValidPointer(map)))
                return false;

            var messages = new ChatMessageRecord[(int)count];
            if (count != 0)
            {
                var blocks = new byte[(int)slots * Layout.PointerSize];
                var records = new byte[Layout.RecordsPerBlock * Layout.PointerSize];
                var metadata = new byte[Layout.RecordMetadataSize];
                if (!ReadExact(map, blocks))
                    return false;

                uint loadedBlock = 0;
                for (int i = 0; i < messages.Length; i++)
                {
                    ulong index = (ulong)first + (uint)i;
                    int slot = (int)((index / Layout.RecordsPerBlock) % slots);
                    uint block = Word(blocks, slot * Layout.PointerSize);
                    if (!ValidPointer(block) || (block != loadedBlock && !ReadExact(block, records)))
                        return false;
                    loadedBlock = block;

                    uint record = Word(records, (int)(index % Layout.RecordsPerBlock) * Layout.PointerSize);
                    if (!ValidPointer(record) || !ReadExact(record, metadata))
                        return false;

                    uint length = Word(metadata, Layout.RecordLengthOffset);
                    uint capacity = Word(metadata, Layout.RecordCapacityOffset);
                    bool inline = capacity < Layout.InlineCapacityLimit;
                    if (length > capacity || length > Layout.MaxTextBytes
                        || (inline && Layout.RecordTextOffset + length >= Layout.RecordLengthOffset))
                        return false;

                    string message;
                    if (inline)
                    {
                        message = Encoding.UTF8.GetString(metadata, Layout.RecordTextOffset, (int)length);
                    }
                    else
                    {
                        uint text = Word(metadata, Layout.RecordTextOffset);
                        if (!ValidPointer(text))
                            return false;
                        var bytes = new byte[(int)length];
                        if (length != 0 && !ReadExact(text, bytes))
                            return false;
                        message = Encoding.UTF8.GetString(bytes);
                    }

                    messages[i] = new ChatMessageRecord(record, message);
                }
            }

            var finalHeader = new byte[Layout.HeaderSize];
            if (!ReadExact((ulong)chat + Layout.HistoryOffset, finalHeader)
                || !header.AsSpan().SequenceEqual(finalHeader)
                || !ReadPointer32(_moduleBase + UiWindowMOffset, out uint finalManager) || finalManager != manager
                || !ReadPointer32((ulong)manager + Layout.WindowOffset, out uint finalChat) || finalChat != chat)
                return false;

            snapshot = new ChatSnapshot(new ChatSessionIdentity(_pid, _moduleBase, _gameStartTicks.Value),
                chat, first, slots, Array.AsReadOnly(messages));
            return true;

            bool ReadExact(ulong address, byte[] buffer) =>
                address is >= 0x10000 and < (1UL << 32)
                && address + (uint)buffer.Length <= (1UL << 32)
                && _read(_pid, address, buffer, out uint bytesRead) && bytesRead == buffer.Length;

            bool ReadPointer32(ulong address, out uint value)
            {
                value = ReadExact(address, pointer) ? Word(pointer, 0) : 0;
                return ValidPointer(value);
            }

            static uint Word(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
            static bool ValidPointer(uint value) => value >= 0x10000;
        }
    }
}
