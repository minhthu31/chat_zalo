namespace Chat.Client.Services;

// Đổi mã lỗi (code) của backend thành câu thông báo cho người dùng. Luôn dựa vào code, không dựa vào message.
public static class PinErrors
{
    public static string ToMessage(string code, bool unpin = false) => code switch
    {
        "NOT_FOUND" => "Không tìm thấy hội thoại hoặc tin nhắn này (có thể đã bị xóa).",
        "CONVERSATION_ACCESS_DENIED" or "GROUP_ACCESS_DENIED" => "Bạn không có quyền với hội thoại này (đã rời nhóm, bị xóa khỏi nhóm hoặc bị chặn).",
        "VALIDATION_ERROR" => "Yêu cầu ghim tin không hợp lệ.",
        "UNAUTHORIZED" => "Phiên đăng nhập hết hạn. Vui lòng đăng nhập lại.",
        "INVALID_CSRF_TOKEN" => "Phiên làm việc hết hạn, vui lòng tải lại trang.",
        "NETWORK_ERROR" => "Mất kết nối tới máy chủ. Vui lòng thử lại.",
        _ => unpin ? "Không bỏ ghim được tin nhắn, vui lòng thử lại." : "Không ghim được tin nhắn, vui lòng thử lại."
    };
}
